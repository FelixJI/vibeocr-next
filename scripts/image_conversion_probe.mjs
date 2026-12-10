// #417 compares the same isolated Portable image conversion workflow on Windows.
import assert from 'node:assert/strict';
import { execFile, spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { once } from 'node:events';
import fs from 'node:fs';
import path from 'node:path';
import { promisify } from 'node:util';
import { fileURLToPath, pathToFileURL } from 'node:url';

const scripts = path.dirname(fileURLToPath(import.meta.url));
const exec = promisify(execFile);
const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const jsonLines = (file) => fs.existsSync(file)
  ? fs.readFileSync(file, 'utf8').trim().split(/\r?\n/).filter(Boolean).map(JSON.parse)
  : [];

function option(name, fallback) {
  const index = process.argv.indexOf(name);
  const value = index < 0 ? fallback : process.argv[index + 1];
  assert(value && !value.startsWith('--'), 'Missing ' + name);
  return value;
}

function contained(parent, child) {
  const relative = path.relative(parent, child);
  return relative === '' || (!relative.startsWith('..') && !path.isAbsolute(relative));
}

// Observe the bytes the real conversion code already consumes. No response cloning,
// canvas rereads, bridge commands, or extra image decodes.
function installWebProbe() {
  const fresh = () => ({ getCount: 0, getBytes: 0, uploadCount: 0, uploadBytes: 0,
    imageLoads: 0, canvasEncodes: 0, longTasks: [], start: null, end: null });
  let round = fresh();
  const resources = new WeakSet();
  const fetch = window.fetch;
  window.fetch = async function (input, init) {
    const current = round;
    const url = new URL(input instanceof Request ? input.url : input, location.href);
    const sameOrigin = url.origin === location.origin;
    const measure = current.start !== null && current.end === null && sameOrigin;
    const isResource = measure && url.pathname.startsWith('/__resource/');
    if (measure && url.pathname === '/__annotation' && init?.method === 'POST') {
      current.uploadCount++;
      current.uploadBytes += init.body.size;
    }
    const response = await fetch.call(this, input, init);
    if (isResource) {
      current.getCount++;
      if (response.ok) resources.add(response);
    }
    return response;
  };
  const blob = Response.prototype.blob;
  Response.prototype.blob = async function () {
    const current = round;
    const result = await blob.call(this);
    if (resources.has(this)) current.getBytes += result.size;
    return result;
  };
  const src = Object.getOwnPropertyDescriptor(HTMLImageElement.prototype, 'src');
  Object.defineProperty(HTMLImageElement.prototype, 'src', {
    ...src, set(value) {
      const current = round;
      if (current.start !== null && current.end === null && String(value).startsWith('blob:'))
        this.addEventListener('load', () => current.imageLoads++, { once: true });
      src.set.call(this, value);
    },
  });
  const encode = HTMLCanvasElement.prototype.toBlob;
  HTMLCanvasElement.prototype.toBlob = function (...args) {
    if (round.start !== null && round.end === null) round.canvasEncodes++;
    return encode.apply(this, args);
  };
  const longTasks = new PerformanceObserver((list) => round.longTasks.push(...list.getEntries()
    .map(({ startTime, duration }) => ({ startTime, duration }))));
  longTasks.observe({ type: 'longtask' });
  window.addEventListener('click', (event) => {
    if (event.isTrusted && event.target.closest('button')?.textContent.trim() === '开始转换')
      round = { ...fresh(), start: performance.now(), startEpoch: Date.now() };
  }, true);
  let committedPreset;
  window.chrome.webview.addEventListener('message', ({ data }) => {
    const message = typeof data === 'string' ? JSON.parse(data) : data;
    if (message.type === 'app.state' && message.payload?.scope === 'settings')
      committedPreset = message.payload.state?.editorPreferences?.output;
  });
  window.imageConversionCommittedPreset = () => committedPreset;
  const status = new MutationObserver(() => {
    const text = document.querySelector('.image-conversion-workspace [role="status"]')?.textContent;
    if (round.start !== null && round.end === null && text?.startsWith('输出完成')) {
      round.end = performance.now();
      round.endEpoch = Date.now();
    }
  });
  status.observe(document.body, { childList: true, subtree: true, characterData: true });
  window.imageConversionEvidence = () => {
    const { longTasks: completed, ...rest } = round;
    const entries = completed.filter(({ startTime, duration }) =>
      startTime < round.end && startTime + duration > round.start);
    return { ...rest, elapsedMs: round.end - round.start, longTasks: entries };
  };
}

function processPeak(samples, round, pid) {
  const during = samples.filter((row) => row.at_ms >= round.startEpoch && row.at_ms <= round.endEpoch);
  const maximum = (value) => during.length ? Math.max(...during.map(value)) : null;
  const total = (procs, predicate) => {
    const group = procs.filter(predicate);
    return group.length ? group.reduce((sum, proc) => sum + proc.ws_bytes, 0) : 0;
  };
  return { sampleCount: during.length,
    hostWorkingSetPeak: maximum(({ procs }) => total(procs, (proc) => proc.pid === pid)),
    webWorkingSetPeak: maximum(({ procs }) => total(procs, (proc) => proc.name.toLowerCase() === 'msedgewebview2.exe')),
    ownedWorkingSetPeak: maximum(({ procs }) => total(procs, () => true)) };
}

async function run() {
  const tooling = fs.realpathSync(option('--tools-root', path.dirname(scripts)));
  const candidate = fs.realpathSync(option('--candidate'));
  const root = path.resolve(option('--run'));
  assert(!contained(candidate, root) && !contained(root, candidate), 'Candidate and run roots overlap');
  assert(!fs.existsSync(path.join(candidate, 'state')), 'Candidate must have fresh state');
  fs.mkdirSync(root);
  const copy = path.join(root, 'candidate');
  const output = path.join(root, 'output');
  const inputs = path.join(root, 'inputs');
  const fixtureScript = path.join(scripts, 'image_conversion_fixtures.py');
  const fixturePython = fs.realpathSync(option('--fixture-python',
    path.join(candidate, 'runtime', 'env', 'runtime-env', 'python.exe')));
  const fixtureCommand = ['run', '--no-project', '--no-python-downloads', '--python',
    fixturePython, 'python', fixtureScript];
  const opaqueDownscale = process.argv.includes('--opaque-downscale');
  const fixtureOptions = opaqueDownscale ? ['--opaque-downscale'] : [];
  const evidence = { candidate, fixturePython, rounds: [], errors: [], valid: false };
  let app;
  let browser;
  let watch;
  let heartbeat;
  let heartbeatEnd;
  let main;
  const helpers = (file) => import(pathToFileURL(path.join(tooling, 'scripts', file)).href);
  const { monitor, connect, freePort, cleanupLineage } = await helpers('smoke_runtime_demand_tools.mjs');
  const { windows, native, area, stopOwned } = await helpers('smoke_native_actions.mjs');
  try {
    await exec('uv', [...fixtureCommand, 'create', inputs, ...fixtureOptions],
      { cwd: tooling, windowsHide: true, timeout: 90000 });
    await exec('robocopy', [candidate, copy, '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/NP', '/XJ', '/MT:12'],
      { windowsHide: true, timeout: 180000 })
      .catch((error) => { if (!Number.isInteger(error.code) || error.code < 1 || error.code > 7) throw error; });
    const config = path.join(copy, 'state', 'config');
    fs.mkdirSync(config, { recursive: true });
    fs.mkdirSync(output);
    fs.writeFileSync(path.join(config, 'app_settings.json'), JSON.stringify({
      image_editor: { preferences: { output: { id: 'default', nameTemplate: '{name}',
        format: 'image/png', quality: 0.9, width: 0, height: 0, closeAfterCopy: false },
      order: ['select', 'hand', 'textSelect', 'rectangle', 'ellipse', 'arrow', 'line', 'polyline',
        'text', 'callout', 'mosaic', 'blur', 'solid', 'spotlight', 'magnifier', 'pen', 'highlighter',
        'numbering', 'objectEraser', 'exclude', 'crop', 'inpaint', 'dupmatch'], hidden: [], shortcuts: {} },
      directory: output },
    }));
    fs.writeFileSync(path.join(output, 'large-alpha.png'), 'existing output sentinel');
    const debugPort = await freePort();
    watch = await monitor(root);
    const executable = path.join(copy, 'app', 'VibeOCR.WinUI.exe');
    const env = Object.fromEntries(Object.entries(process.env).filter(([name]) =>
      !/^(VIBEOCR|WEBVIEW2)_/i.test(name)));
    Object.assign(env, {
      WEBVIEW2_USER_DATA_FOLDER: path.join(root, 'webview'),
      WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS: '--remote-debugging-port=' + debugPort + ' --remote-debugging-address=127.0.0.1',
      VIBEOCR_SUPERVISOR_HEALTH_TRACE: path.join(root, 'health.jsonl'),
      // Existing test isolation changes instance names, leaving public conversion commands active.
      VIBEOCR_SELF_TEST_SMOKE: 'native-actions-e2e',
      VIBEOCR_SELF_TEST_INSTANCE: randomUUID().replaceAll('-', ''),
    });
    app = spawn(executable, ['--profile', 'production', '--install-root', copy],
      { cwd: path.dirname(executable), env, stdio: 'ignore' });
    assert(Number.isSafeInteger(app.pid), 'App spawn failed');
    evidence.pid = app.pid;
    fs.writeFileSync(path.join(root, 'root-pid.txt'), String(app.pid));
    const connection = await connect(app, debugPort);
    browser = connection.browser;
    const { page } = connection;
    const link = page.getByRole('link', { name: '图像转换', exact: true });
    await link.click();
    const add = page.getByRole('button', { name: '添加图片', exact: true });
    await add.waitFor();
    main = (await windows(app.pid)).filter((item) => item.Visible && area(item) > 20000)
      .sort((a, b) => area(b) - area(a))[0];
    assert(main, 'Owned WinUI window missing');
    const heartbeatPath = path.join(root, 'host-responsiveness.jsonl');
    const heartbeatStop = path.join(root, 'stop-heartbeat');
    heartbeat = spawn('uv', [...fixtureCommand, 'heartbeat',
      heartbeatPath, heartbeatStop, String(main.Handle), String(app.pid)],
    { cwd: tooling, windowsHide: true, stdio: ['ignore', 'ignore', 'inherit'] });
    heartbeatEnd = once(heartbeat, 'exit').then(([status]) => assert.equal(status, 0, 'Host heartbeat failed'));
    heartbeatEnd.catch(() => {});
    const heartbeatDeadline = Date.now() + 15000;
    while (!fs.existsSync(heartbeatPath)) {
      assert(heartbeat.exitCode === null && Date.now() < heartbeatDeadline, 'Host heartbeat unavailable');
      await wait(50);
    }
    await page.evaluate(installWebProbe);
    const addFiles = async (names) => {
      for (const name of names) {
        await add.click();
        await native('codes-open-file', { Handle: main.Handle, AppPid: app.pid, FilePath: path.join(inputs, name) });
        await page.getByText(name, { exact: true }).waitFor({ timeout: 15000 });
      }
    };
    const start = page.getByRole('button', { name: '开始转换', exact: true });
    const measure = async (name, expected) => {
      await start.click();
      const terminal = page.getByRole('status').filter({ hasText: /^输出完成/ });
      await terminal.waitFor({ timeout: 120000 });
      await page.waitForFunction(() => window.imageConversionEvidence().end !== null);
      const status = await terminal.textContent();
      await wait(150);
      const measurement = await page.evaluate(() => window.imageConversionEvidence());
      evidence.rounds.push({ name, status, ...measurement });
      assert.match(status, expected);
    };
    await addFiles(['large-alpha.png', 'large-rotated.jpg']);
    await measure('large-png-original', /成功 2，失败\/非图片 0/);
    await page.getByText('输出预设', { exact: true }).click();
    await page.getByLabel('预设格式', { exact: true }).selectOption('image/jpeg');
    await page.getByLabel('预设压缩品质', { exact: true }).fill('73');
    await page.getByLabel('预设宽度', { exact: true }).fill('1857');
    await page.getByLabel('预设高度', { exact: true }).fill('1203');
    await page.getByRole('button', { name: '保存输出预设', exact: true }).click();
    await page.waitForFunction(() => {
      const preset = window.imageConversionCommittedPreset();
      return preset?.format === 'image/jpeg' && preset.quality === 0.73 &&
        preset.width === 1857 && preset.height === 1203;
    }, null, { timeout: 15000 });
    await measure('large-jpeg-resized', /成功 2，失败\/非图片 0/);
    await page.getByRole('button', { name: '清空队列', exact: true }).click();
    await addFiles(['first-frame.gif', 'first-page.tiff', 'corrupt.png']);
    await measure('special-formats', /成功 2，失败\/非图片 1/);
    if (opaqueDownscale) {
      await page.getByRole('button', { name: '清空队列', exact: true }).click();
      await addFiles(['opaque-png.png', 'opaque-bmp.bmp']);
      await measure('opaque-downscale', /成功 2，失败\/非图片 0/);
    }
    assert.equal(fs.readFileSync(path.join(output, 'large-alpha.png'), 'utf8'), 'existing output sentinel');
    const report = await exec('uv', [...fixtureCommand, 'inspect', output, ...fixtureOptions],
      { cwd: tooling, windowsHide: true, timeout: 90000 });
    evidence.outputs = JSON.parse(report.stdout);
    evidence.valid = true;
  } catch (error) {
    evidence.errors.push(error.stack);
    if (app?.exitCode !== null && app?.exitCode !== undefined) evidence.earlyExitCode = app.exitCode;
  } finally {
    if (heartbeat) {
      fs.writeFileSync(path.join(root, 'stop-heartbeat'), '');
      await heartbeatEnd.catch((error) => evidence.errors.push(error.message));
    }
    if (browser) await browser.close().catch((error) => evidence.errors.push(error.message));
    await stopOwned(app, 'quit', { Handle: main?.Handle, AppPid: app?.pid })
      .catch((error) => evidence.errors.push(error.message));
    if (watch) {
      fs.writeFileSync(path.join(root, 'stop-monitor'), '');
      await watch.finished.catch((error) => evidence.errors.push(error.message));
      await cleanupLineage(root).catch((error) => evidence.errors.push(error.message));
    }
    const samples = jsonLines(path.join(root, 'process-samples.jsonl'));
    const ui = jsonLines(path.join(root, 'host-responsiveness.jsonl'));
    const starts = jsonLines(path.join(root, 'process-starts.jsonl'));
    evidence.ownedStarts = starts.map(({ name, pid, started_ms, webview_role, class: kind }) =>
      ({ name, pid, started_ms, webview_role, kind }));
    evidence.healthTraceRows = jsonLines(path.join(root, 'health.jsonl')).length;
    evidence.rounds = evidence.rounds.map((round) => ({ ...round, memory: processPeak(samples, round, app.pid),
      hostUi: ui.filter((sample) => sample.at_ms >= round.startEpoch && sample.at_ms <= round.endEpoch) }));
    evidence.valid &&= evidence.errors.length === 0;
    fs.writeFileSync(path.join(root, 'result.json'), JSON.stringify(evidence, null, 2));
  }
  console.log(JSON.stringify({ root, valid: evidence.valid, errors: evidence.errors,
    rounds: evidence.rounds.map(({ name, elapsedMs, getBytes, uploadBytes, canvasEncodes }) =>
      ({ name, elapsedMs, getBytes, uploadBytes, canvasEncodes })) }));
  process.exitCode = evidence.valid ? 0 : 1;
}

if (process.argv.includes('--self-check')) {
  assert.deepEqual(processPeak([{ at_ms: 1, procs: [{ pid: 5, name: 'App', ws_bytes: 7 }] }],
    { startEpoch: 1, endEpoch: 2 }, 5), { sampleCount: 1, hostWorkingSetPeak: 7, webWorkingSetPeak: 0, ownedWorkingSetPeak: 7 });
} else {
  assert.equal(process.platform, 'win32', 'Windows desktop required');
  await run();
}