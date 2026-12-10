// #216 CP1: identical observation seam before/after; 3 fresh App/UDF batches,
// 20+1+1 real native editor cycles. No OCR, browser pool or renderer prewarming.
import assert from 'node:assert/strict';
import { spawn, execFile } from 'node:child_process';
import { once } from 'node:events';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { randomUUID } from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';

const exec = promisify(execFile);
const read = (file) => JSON.parse(fs.readFileSync(file, 'utf8'));
const lines = (file) => fs.readFileSync(file, 'utf8').split(/\r?\n/).filter(Boolean).map(JSON.parse);
const mib = 1024 * 1024;
const fullCycles = [20, 1, 1];
const historyPairs = [['off', 'on'], ['on', 'off'], ['on', 'off'], ['off', 'on']];
const timingProtocol = {
  start: 'Synthetic capture started.',
  end: 'Host accepted capture-pixel-ready and the native editor set WebView opacity to 1 (presented).',
  cold: 'First editor after main bridge-ready, with a fresh App process and WebView2 user data folder.',
  warm: 'A new editor WebView in the same main App process and user data folder.',
  statistics: 'Median averages the two middle values for even samples. P95 is nearest rank.',
};

export function statistics(values) {
  assert(values.length > 0, 'Measurement samples are missing.');
  assert(values.every((value) => Number.isFinite(value) && value >= 0), 'Invalid measurement value.');
  const sorted = [...values].sort((a, b) => a - b);
  const middle = Math.floor(sorted.length / 2);
  return { count: sorted.length,
    median: sorted.length % 2 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2,
    p95: sorted[Math.ceil(sorted.length * 0.95) - 1], max: sorted.at(-1) };
}

export function attachWorkingSets(health, samples, appPid, supervisorPid = null) {
  assert(samples.length, 'Owned process samples are missing.');
  for (const sample of samples)
    assert(Number.isFinite(sample.started_at_ms) && sample.started_at_ms <= sample.at_ms, 'Invalid working-set sample interval.');
  return health.rows.map((row) => {
    const closed = samples.filter((sample) => sample.started_at_ms >= row.closed_at_ms &&
      sample.at_ms <= row.settled_at_ms);
    assert(closed.length, `No closed working-set sample for cycle ${row.cycle}.`);
    const app = [], webview = [];
    for (const sample of closed) {
      const ownApp = sample.procs.find((proc) => proc.pid === appPid);
      const web = sample.procs.filter((proc) => proc.name.toLowerCase() === 'msedgewebview2.exe');
      assert(ownApp && web.length, 'App/shared WebView working set is missing.');
      app.push(ownApp.ws_bytes);
      webview.push(web.reduce((sum, proc) => sum + proc.ws_bytes, 0));
    }
    const active = samples.filter((sample) => sample.started_at_ms >= row.command_at_ms &&
      sample.at_ms <= row.settled_at_ms);
    const supervisor = supervisorPid === null ? {} : {
      supervisor_observed_peak_bytes: statistics(active.flatMap(sample =>
        sample.procs.filter(proc => proc.pid === supervisorPid).map(proc => proc.ws_bytes))).max,
      supervisor_closed_median_bytes: statistics(closed.flatMap(sample =>
        sample.procs.filter(proc => proc.pid === supervisorPid).map(proc => proc.ws_bytes))).median,
    };
    const roles = {};
    const appPeak = [], webPeak = [];
    for (const sample of active) {
      const counts = {};
      const ownApp = sample.procs.find((proc) => proc.pid === appPid);
      assert(ownApp, 'App peak working-set evidence missing.');
      appPeak.push(ownApp.ws_bytes);
      webPeak.push(sample.procs.filter((proc) => proc.name.toLowerCase() === 'msedgewebview2.exe')
        .reduce((sum, proc) => sum + proc.ws_bytes, 0));
      for (const proc of sample.procs.filter((proc) => proc.name.toLowerCase() === 'msedgewebview2.exe')) {
        const role = proc.webview_role ?? 'unknown';
        counts[role] = (counts[role] ?? 0) + 1;
      }
      for (const [role, count] of Object.entries(counts)) roles[role] = Math.max(roles[role] ?? 0, count);
    }
    return { ...row, working_set: { closed_sample_count: closed.length,
      app_closed_median_bytes: statistics(app).median,
      webview_closed_median_bytes: statistics(webview).median,
      app_observed_peak_bytes: statistics(appPeak).max, webview_observed_peak_bytes: statistics(webPeak).max,
      webview_role_observed_peaks: roles, ...supervisor } };
  });
}

export function summarize(batches) {
  assert.equal(batches.length, 3, 'Expected exactly 3 cold batches.');
  for (const [index, batch] of batches.entries()) validateBatch(batch, fullCycles[index]);
  const rows = batches.flatMap((batch) => batch.health.rows);
  assertSameDimensions(rows);
  const cold = statistics(rows.filter((row) => row.temperature === 'cold').map((row) => row.capture_to_presented_ms));
  const warm = statistics(rows.filter((row) => row.temperature === 'warm').map((row) => row.capture_to_presented_ms));
  const dispatch = statistics([...rows.flatMap((row) => row.dispatch_lag_ms),
    ...batches.flatMap((batch) => batch.health.dispatch_tail_ms ?? [])]);
  const twenty = batches[0].health.rows;
  const closedGrowth = {};
  const gateViolations = [];
  for (const [name, field] of Object.entries({ app: 'app_closed_median_bytes', webview: 'webview_closed_median_bytes' })) {
    const early = statistics(twenty.slice(1, 5).map((row) => row.working_set[field])).median;
    const late = statistics(twenty.slice(-5).map((row) => row.working_set[field])).median;
    const allowance = Math.max(32 * mib, early * 0.1);
    const passed = late - early <= allowance;
    closedGrowth[name] = { early_median_bytes: early, late_median_bytes: late,
      growth_bytes: late - early, allowance_bytes: allowance, passed };
    if (!passed) gateViolations.push(`${name} closed working set growth ${late - early} bytes exceeds ${allowance} bytes.`);
  }
  return { row_count: rows.length,
    cold: { count: cold.count, median_ms: cold.median, max_ms: cold.max },
    warm: { count: warm.count, median_ms: warm.median, p95_ms: warm.p95, max_ms: warm.max },
    ui_dispatch_lag: { count: dispatch.count, median_ms: dispatch.median, p95_ms: dispatch.p95, max_ms: dispatch.max },
    closed_working_set_growth: closedGrowth, gate_violations: gateViolations,
    working_set_observed_peaks: { app_bytes: Math.max(...rows.map((row) => row.working_set.app_observed_peak_bytes)),
      webview_bytes: Math.max(...rows.map((row) => row.working_set.webview_observed_peak_bytes)) },
    frozen_after_budgets: { cold_median_ms: cold.median * 1.1 + 16,
      warm_p95_ms: warm.p95 * 1.1 + 16, ui_dispatch_p95_ms: Math.max(dispatch.p95 * 1.1 + 16, 32) },
  };
}

function validateBatch(batch, cycles) {
  assert.equal(batch.state, 'passed', batch.error ?? batch.cleanup_error ?? batch.evidence_error ?? 'Invalid batch evidence.');
  assert.equal(batch.health.schema_version, 1);
  assert.equal(batch.health.state, 'passed', batch.health.error ?? 'Native measurement failed.');
  assert.equal(batch.health.rows.length, cycles);
  assert.equal(batch.health.callbacks_after_stop, 0);
  assert.equal(batch.health.submit_attempts, 0);
  assert.equal(batch.health.startup_ensure_attempts, 0);
  assert.equal(batch.zero_evidence.root_pid_seen, true);
  assert.equal(batch.zero_evidence.applog_non_empty, true);
  assert.deepEqual(batch.zero_evidence.applog_forbidden_hits, []);
  assert.equal(batch.health.inference_attached, false);
  assert.equal(batch.zero_evidence.violations.length, 0, JSON.stringify(batch.zero_evidence.violations));
  for (const [cycle, row] of batch.health.rows.entries()) {
    assert.equal(row.cycle, cycle + 1);
    assert.equal(row.temperature, cycle === 0 ? 'cold' : 'warm');
    assert.deepEqual(row.before, batch.health.baseline);
    assert.deepEqual(row.closed, batch.health.baseline);
    assert.equal(row.ready.Subscriptions, row.before.Subscriptions + 1);
    assert.equal(row.ready.EditorWebViews, 1);
    assert.equal(row.ready.TotalWebViews, 2);
    assert.equal(row.ready.Resources, row.before.Resources + 1);
    assert(row.dispose_ms <= 5000, 'Dispose exceeded 5s.');
    assert(row.capture.Width > 0 && row.capture.Height > 0 &&
      row.capture.WhitePixels >= 10000 && row.capture.DarkPixels >= 100);
    assert(row.dispatch_lag_ms.length, 'UI dispatch samples are missing.');
    for (const metric of ['capture_to_presented_ms', 'capture_complete_to_presented_ms',
      'editor_to_presented_ms', 'command_to_presented_ms', 'dispose_ms']) statistics([row[metric]]);
    assert(Number.isFinite(row.working_set?.app_closed_median_bytes) &&
      Number.isFinite(row.working_set?.webview_closed_median_bytes), 'Working set evidence missing.');
  }
}

function assertSameDimensions(rows) {
  const firstCapture = rows[0].capture;
  assert(rows.every((row) => row.capture.Width === firstCapture.Width && row.capture.Height === firstCapture.Height),
    'Capture dimensions changed between inputs.');
}

export function validateHistoryBatch(batch, history) {
  validateBatch(batch, 1);
  const [row] = batch.health.rows;
  const observed = batch.health.diagnostic;
  assert(observed, 'Cold history diagnostic is missing.');
  const enabled = history === 'on';
  assert.equal(observed.requested_history, history);
  assert.equal(observed.history_at_startup, enabled);
  assert.equal(observed.history_enabled, enabled);
  assert.equal(observed.history_entries, enabled ? 1 : 0);
  assert(enabled ? observed.history_png_bytes > 0 : observed.history_png_bytes === 0, 'Missing persisted history evidence.');
  assert(typeof observed.webview_version === 'string' && observed.webview_version.length);
  const ordered = (times) => {
    statistics(times);
    assert(times.every((time, index) => index === 0 || time >= times[index - 1]), 'Diagnostic timestamps are out of order.');
  };
  const create = row.capture_complete_to_presented_ms - row.editor_to_presented_ms;
  const stages = row.editor_stages_from_create_ms;
  ordered([observed.input_publish_started_ms, observed.input_published_ms, create]);
  statistics([observed.capture_pixel_ready_ms]);
  ordered([stages.loaded, stages.webview_initialized, stages.bootstrap_received,
    stages.bridge_ready, observed.capture_pixel_ready_ms - create, row.editor_to_presented_ms]);
  if (enabled && observed.history_scheduling === 'after-presented')
    ordered([row.capture_complete_to_presented_ms, observed.history_started_ms, observed.history_encoded_ms,
      observed.history_recorded_ms]);
  else if (enabled) ordered([observed.input_published_ms, observed.history_started_ms,
    observed.history_encoded_ms, observed.history_recorded_ms, create]);
  else for (const field of ['history_started_ms', 'history_encoded_ms', 'history_recorded_ms'])
    assert.equal(observed[field], null, 'History work occurred with history disabled.');
  const { selected_input: selected, capture_background: background, javascript, css } = observed.resources;
  assert(selected.bytes > 0 && selected.bytes === observed.selected_input_bytes * selected.responses,
    'Selected input response size differs from published input.');
  assert(background.bytes > 0, 'Missing frozen background response.');
  assert(javascript.bytes > 0 && css.bytes > 0, 'Missing packaged JS/CSS responses.');
  for (const resource of Object.values(observed.resources))
    ordered([resource.first_request_ms, resource.last_response_ms, observed.capture_pixel_ready_ms]);
}

function frozenBudgets(summary) {
  const budgets = summary?.frozen_after_budgets;
  assert(budgets && Object.values(budgets).every((value) => Number.isFinite(value) && value >= 0),
    'Frozen before budgets missing.');
  assert.deepEqual(Object.keys(budgets).sort(), ['cold_median_ms', 'ui_dispatch_p95_ms', 'warm_p95_ms']);
  return budgets;
}

export function validateBaseline(before) {
  assert.equal(before.schema_version, 1, 'Invalid before schema.');
  assert.equal(before.measurement_complete, true, 'Before observations are incomplete.');
  const observed = summarize(before.batches);
  for (const field of ['row_count', 'cold', 'warm', 'ui_dispatch_lag', 'closed_working_set_growth',
    'working_set_observed_peaks', 'gate_violations'])
    assert.deepEqual(before.summary?.[field], observed[field], `Before ${field} differs from raw observations.`);
  frozenBudgets(before.summary);
  return before.summary;
}

export function checkAfter(summary, baseline) {
  const budgets = frozenBudgets(baseline);
  summary.frozen_after_budgets = budgets;
  summary.performance_comparison = {};
  for (const [label, metric, observed] of [
    ['Cold median', 'cold_median_ms', summary.cold.median_ms],
    ['Warm p95', 'warm_p95_ms', summary.warm.p95_ms],
    ['UI dispatch p95', 'ui_dispatch_p95_ms', summary.ui_dispatch_lag.p95_ms],
  ]) {
    const passed = observed <= budgets[metric];
    summary.performance_comparison[metric] = { observed_ms: observed, budget_ms: budgets[metric], passed };
    if (!passed) summary.gate_violations.push(`${label} ${observed}ms exceeds frozen before budget ${budgets[metric]}ms.`);
  }
  assert.equal(summary.gate_violations.length, 0, summary.gate_violations.join('; '));
  return budgets;
}

function contained(parent, child) {
  const relative = path.relative(parent, child);
  return relative === '' || (!relative.startsWith('..') && !path.isAbsolute(relative));
}
function option(name, required = true) {
  const index = process.argv.indexOf(name);
  if (index < 0 && !required) return null;
  assert(index > 0 && index + 1 < process.argv.length, `Missing ${name}.`);
  return fs.realpathSync(process.argv[index + 1]);
}

async function batchRun(candidate, root, cycleCount, helpers, { replacement = false, catalogMode = null, history = null } = {}) {
  fs.mkdirSync(root);
  // capture-first-frame 握手（非 replacement）：marker 让采样器在 root 登记后
  // 发出首样本回执；App 端经 VIBEOCR_CAPTURE_FIRST_FRAME_MONITOR 有界等待，
  // 消除 CIM 晚登记导致的首帧空样本窗口。
  if (!replacement) fs.writeFileSync(path.join(root, 'expect-root-receipt'), 'ready');
  const copy = path.join(root, 'candidate');
  const record = { root, app_pid: null, health: null, state: 'failed' };
  let child, watch, exit, deadline;
  try {
    await exec('robocopy', [candidate, copy, '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/NP'],
      { timeout: 30 * 60 * 1000, windowsHide: true }).catch((error) => {
      if (!Number.isInteger(error.code) || error.code < 1 || error.code > 7) throw error;
    });
    assert(!fs.existsSync(path.join(copy, 'state')), 'Copied candidate has prior state.');
    if (history === 'on') {
      const fixture = path.join(copy, 'state', 'screenshots');
      fs.mkdirSync(fixture, { recursive: true });
      fs.writeFileSync(path.join(fixture, 'index.json'), JSON.stringify({ enabled: true, lastKey: null, entries: [] }));
    }
    watch = await helpers.monitor(root);
    const env = { ...process.env };
    for (const key of Object.keys(env))
      if (key.startsWith('VIBEOCR_SELF_TEST') || key.startsWith('VIBEOCR_SOAK') ||
          key.startsWith('VIBEOCR_CAPTURE_FIRST_FRAME') || key.startsWith('VIBEOCR_CAPTURE_REPLACEMENT') || key === 'WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS') delete env[key];
    Object.assign(env, { VIBEOCR_SELF_TEST_SMOKE: replacement ? 'capture-replacement-e2e' : 'capture-first-frame-e2e',
      VIBEOCR_SELF_TEST_INSTANCE: randomUUID().replaceAll('-', ''),
      VIBEOCR_CAPTURE_FIRST_FRAME_CYCLES: String(cycleCount),
      VIBEOCR_CAPTURE_FIRST_FRAME_HEALTH: path.join(root, 'capture-first-frame-health.json'),
      VIBEOCR_CAPTURE_FIRST_FRAME_MONITOR: root,
      WEBVIEW2_USER_DATA_FOLDER: path.join(root, 'webview') });
    if (catalogMode) env.VIBEOCR_CAPTURE_FIRST_FRAME_CATALOG_BUSY = '1';
    if (history) env.VIBEOCR_CAPTURE_FIRST_FRAME_HISTORY = history;
    if (replacement) {
      delete env.VIBEOCR_CAPTURE_FIRST_FRAME_CYCLES;
      delete env.VIBEOCR_CAPTURE_FIRST_FRAME_HEALTH;
      delete env.VIBEOCR_CAPTURE_FIRST_FRAME_MONITOR;
      env.VIBEOCR_CAPTURE_REPLACEMENT_HEALTH = path.join(root, 'capture-replacement-health.json');
    }
    const executable = path.join(copy, 'app', 'VibeOCR.WinUI.exe');
    child = spawn(executable, ['--profile', 'production', '--install-root', copy],
      { cwd: path.dirname(executable), env, windowsHide: true, stdio: 'ignore' });
    assert(Number.isSafeInteger(child.pid), 'App did not spawn.');
    record.app_pid = child.pid;
    exit = once(child, 'exit');
    exit.catch(() => {});
    fs.writeFileSync(path.join(root, 'root-pid.txt'), String(child.pid));
    const timeout = new Promise((_, reject) => {
      deadline = setTimeout(() => reject(new Error('Capture batch exceeded 180s.')), 180000);
      deadline.unref();
    });
    await Promise.race([exit, timeout]);
    assert.equal(child.exitCode, 0, 'App exit failed.');
    record.health = read(path.join(root, replacement ? 'capture-replacement-health.json' : 'capture-first-frame-health.json'));
    assert.equal(record.health.state, 'passed', record.health.error ?? 'Native capture failed.');
    if (!replacement && !history)
      assert(fs.statSync(path.join(root, 'capture-first-frame-preview.png')).size > 100, 'Real WebView preview missing.');
  } catch (error) { record.error = error.stack ?? String(error); }
  finally {
    clearTimeout(deadline);
    if (child && child.exitCode === null && child.signalCode === null) {
      try {
        const { stopOwned } = await import('./smoke_native_actions.mjs');
        await stopOwned(child, 'quit', {});
      } catch (error) { record.cleanup_error = error.stack ?? String(error); }
    }
    if (watch) {
      try {
        fs.writeFileSync(path.join(root, 'stop-monitor'), 'stop');
        let monitorDeadline;
        try {
          await Promise.race([watch.finished, new Promise((_, reject) => {
            monitorDeadline = setTimeout(() => reject(new Error('Process monitor did not stop within 15s.')), 15000);
            monitorDeadline.unref();
          })]);
        } finally { clearTimeout(monitorDeadline); }
        await helpers.cleanupLineage(root);
      } catch (error) { record.cleanup_error = error.stack ?? String(error); }
    }
    try {
      const evidence = helpers.zeroEvidence(copy, root, record.app_pid, { expectStartupPrepare: catalogMode !== null });
      if (catalogMode) record.catalog_runtime_evidence = evidence;
      else record.zero_evidence = evidence;
      assert.equal(evidence.violations.length, 0, JSON.stringify(evidence.violations));
      record.monitor = read(path.join(root, 'monitor-info.json'));
      if (record.health && !replacement) record.health.rows = attachWorkingSets(record.health,
        lines(path.join(root, 'process-samples.jsonl')), record.app_pid,
        catalogMode ? record.health.catalog_supervisor?.pid ?? null : null);
      if (!record.error && !record.cleanup_error && record.health?.state === 'passed') record.state = 'passed';
    } catch (error) { record.evidence_error = error.stack ?? String(error); }
    fs.writeFileSync(path.join(root, 'result.json'), JSON.stringify(record, null, 2));
  }
  return record;
}

async function recordHistoryPairs(candidate, work, helpers) {
  const root = path.join(work, `capture429-${randomUUID().replaceAll('-', '')}`);
  fs.mkdirSync(root);
  const record = { schema_version: 1, issue: 429, state: 'failed', root, timing_protocol: timingProtocol,
    source_identity: read(path.join(candidate, 'app/metadata/component-identities.json')).project,
    environment: { os: os.release(), architecture: os.arch(), cpu: os.cpus()[0]?.model,
      total_memory_bytes: os.totalmem(), node: process.version },
    planned_pairs: historyPairs, cold_per_arm: 4, warm_count: 0,
    stopping_rule: 'One attempt per entry in order. Preserve failures and stop early if owned cleanup is unverified.',
    samples: [] };
  const save = () => fs.writeFileSync(path.join(root, 'result.json'), JSON.stringify(record, null, 2));
  save();
  try {
    for (const [index, history] of historyPairs.flat().entries()) {
      const batch = await batchRun(candidate, path.join(root, `sample-${index + 1}-${history}`), 1, helpers, { history });
      const sample = { pair: Math.floor(index / 2) + 1, history, batch, valid: false };
      record.samples.push(sample);
      try {
        validateHistoryBatch(batch, history);
        sample.valid = true;
      } catch (error) { sample.error = error.message; }
      save();
      assert(!batch.cleanup_error, batch.cleanup_error);
    }
    const valid = record.samples.filter(sample => sample.valid);
    assert.equal(valid.length, historyPairs.flat().length, 'One or more cold observations failed.');
    assertSameDimensions(valid.flatMap(sample => sample.batch.health.rows));
    for (const field of ['dpi', 'diagnostic.webview_version']) {
      const values = valid.map(({ batch }) => field.split('.').reduce((value, key) => value[key], batch.health));
      assert(values.every(value => value === values[0]), `Paired environment changed: ${field}.`);
    }
    record.state = 'passed';
  } catch (error) { record.error = error.message; }
  save();
  return record;
}

// The independent lifecycle entry reuses owned launch/monitor/cleanup, without
// joining the frozen 22-row timing or working-set performance comparison.
export async function runCaptureReplacementBatch(candidate, root, helpers) {
  return batchRun(candidate, root, 1, helpers, { replacement: true });
}

export function summarizeBusyCatalog(batch, mode) {
  assert.equal(batch.state, 'passed', batch.error ?? batch.cleanup_error ?? batch.evidence_error);
  assert(mode === 'before' || mode === 'after');
  const { health, catalog_runtime_evidence: evidence } = batch;
  assert.equal(health.schema_version, 1);
  assert.equal(health.smoke, 'capture-catalog-busy-e2e');
  assert.equal(health.callbacks_after_stop, 0);
  assert.equal(health.inference_attached, true);
  assert.equal(health.startup_ensure_attempts, 1);
  assert.equal(health.submit_attempts, 0);
  assert(health.catalog_supervisor.instance_id.length > 0, 'Attached instance id missing.');
  const starts = evidence.process_starts.filter(entry => entry.class === 'supervisor');
  assert.equal(starts.length, 1);
  assert.equal(starts[0].pid, health.catalog_supervisor.pid, 'The attached Supervisor was not the owned process.');
  assert.deepEqual(health.rows.map(row => row.temperature), ['cold', 'warm']);
  for (const row of health.rows) {
    const gate = row.catalog_gate;
    statistics([gate.bootstrap_after_enter_ms, gate.barrier_release_after_enter_ms,
      gate.refresh_completed_after_enter_ms, gate.native_reveal_after_enter_ms]);
    assert(gate.bootstrap_after_enter_ms < gate.barrier_release_after_enter_ms &&
      gate.barrier_release_after_enter_ms <= gate.refresh_completed_after_enter_ms &&
      gate.bootstrap_after_enter_ms <= gate.native_reveal_after_enter_ms, 'Invalid Settings gate order.');
    assert.equal(gate.native_reveal_while_held,
      gate.native_reveal_after_enter_ms < gate.barrier_release_after_enter_ms);
    assert.deepEqual(row.before, health.baseline);
    assert.deepEqual(row.closed, health.baseline);
  }
  const dispatch = statistics([...health.rows.flatMap(row => row.dispatch_lag_ms), ...health.dispatch_tail_ms]);
  const [cold, warm] = health.rows.map(row => ({
    capture_to_presented_ms: row.capture_to_presented_ms,
    editor_to_presented_ms: row.editor_to_presented_ms,
    synthetic_capture_ms: row.synthetic_capture_ms,
    catalog_gate: row.catalog_gate,
    resource_transfers: row.resource_transfers ?? null,
    working_set: row.working_set,
  }));
  const passesGateOrder = health.rows.every(({ catalog_gate: gate }) => mode === 'after'
    ? gate.native_reveal_while_held : gate.native_reveal_after_enter_ms >= gate.refresh_completed_after_enter_ms);
  return { passes_gate_order: passesGateOrder,
    cold, warm, ui_dispatch_lag_ms: dispatch, supervisor: health.catalog_supervisor };
}

async function main() {
  if (process.argv.includes('--self-check')) {
    const { runSelfCheck } = await import('../tests/node/smoke_capture_first_frame.test.mjs');
    runSelfCheck();
    console.log('Capture first-frame measurement self-check: passed');
    return;
  }
  assert.equal(process.platform, 'win32', 'Real Windows desktop required.');
  const candidate = option('--candidate'), work = option('--work');
  const baselinePath = option('--baseline', false);
  const historyDiagnostic = process.argv.includes('--diagnose-history');
  const historyOnce = process.argv.includes('--verify-history-once');
  const catalogIndex = process.argv.indexOf('--catalog-busy');
  const catalogMode = catalogIndex < 0 ? null : process.argv[catalogIndex + 1];
  assert(catalogMode === null || catalogMode === 'before' || catalogMode === 'after',
    'Expected --catalog-busy before or --catalog-busy after.');
  assert(!catalogMode || !baselinePath, 'Catalog-busy evidence is independent of the frozen zero-Runtime baseline.');
  assert(!(historyDiagnostic && historyOnce), 'Choose one history smoke.');
  assert(!(historyDiagnostic || historyOnce) || (!catalogMode && !baselinePath),
    'History smoke is independent of the frozen 22-row gate.');
  assert(!contained(candidate, work) && !contained(work, candidate), 'Candidate/Work must not nest.');
  for (const marker of ['app/VibeOCR.WinUI.exe', 'app/metadata/product-layout.json',
    'runtime/backend/runtime-manifest.json', 'runtime/env/runtime-env/python.exe'])
    assert(fs.statSync(path.join(candidate, marker)).isFile(), `Candidate marker missing: ${marker}`);
  assert(!fs.existsSync(path.join(candidate, 'state')), 'Source candidate must have no state.');
  const helpers = await import('./smoke_runtime_demand_tools.mjs');
  if (historyOnce) {
    const root = path.join(work, `capture433-on-${randomUUID().replaceAll('-', '')}`);
    const batch = await batchRun(candidate, root, 1, helpers, { history: 'on' });
    const record = { schema_version: 1, issue: 433, state: 'failed', root, timing_protocol: timingProtocol,
      source_identity: read(path.join(candidate, 'app/metadata/component-identities.json')).project, batch };
    try {
      assert.equal(batch.health?.diagnostic?.history_scheduling, 'after-presented');
      validateHistoryBatch(batch, 'on');
      const { history_png_bytes: bytes } = batch.health.diagnostic;
      const screenshotFolder = path.join(root, 'candidate', 'state', 'screenshots');
      const history = read(path.join(screenshotFolder, 'index.json'));
      assert(history.enabled && history.entries.length === 1);
      const [entry] = history.entries;
      assert.match(entry.id, /^[0-9a-f]{32}$/);
      assert.equal(entry.key, batch.health.diagnostic.history_session_key);
      assert.equal(history.lastKey, entry.key);
      assert.equal(entry.bytes, bytes);
      assert.equal(fs.statSync(path.join(screenshotFolder, entry.id, 'image.png')).size, bytes);
      record.state = 'passed';
    } catch (error) { record.error = error.stack ?? String(error); }
    fs.writeFileSync(path.join(root, 'history-result.json'), JSON.stringify(record, null, 2));
    console.log(JSON.stringify({ state: record.state, root, error: record.error }));
    process.exitCode = record.state === 'passed' ? 0 : 1;
    return;
  }
  if (historyDiagnostic) {
    const record = await recordHistoryPairs(candidate, work, helpers);
    console.log(JSON.stringify({ state: record.state, root: record.root,
      valid_samples: record.samples.filter(sample => sample.valid).length, error: record.error }));
    process.exitCode = record.state === 'passed' ? 0 : 1;
    return;
  }
  if (catalogMode) {
    const root = path.join(work, `catalog416-${catalogMode}-${randomUUID().replaceAll('-', '')}`);
    const batch = await batchRun(candidate, root, 2, helpers, { catalogMode });
    const record = { schema_version: 1, issue: 416, mode: catalogMode, state: 'failed', measurement_complete: false,
      root, source_identity: read(path.join(candidate, 'app/metadata/component-identities.json')).project, batch };
    try {
      record.summary = summarizeBusyCatalog(batch, catalogMode);
      record.measurement_complete = true;
      assert(record.summary.passes_gate_order, 'Native reveal order differs from the requested busy-directory phase.');
      record.state = catalogMode === 'before' ? 'observed' : 'passed';
    } catch (error) { record.error = error.stack ?? String(error); }
    fs.writeFileSync(path.join(root, 'result.json'), JSON.stringify(record, null, 2));
    console.log(JSON.stringify({ state: record.state, root, summary: record.summary, error: record.error }));
    process.exitCode = record.state === 'failed' ? 1 : 0;
    return;
  }
  const root = path.join(work, `capture216-${randomUUID().replaceAll('-', '')}`);
  fs.mkdirSync(root);
  const record = { schema_version: 1, issue: 216, state: 'failed', measurement_complete: false, root,
    source_identity: read(path.join(candidate, 'app/metadata/component-identities.json')).project,
    timing_protocol: { ...timingProtocol, cycles: fullCycles, cold_count: 3, warm_count: 19 },
    batches: [], coverage_gaps: ['Only this physical monitor/DPI; mixed DPI and negative-coordinate secondary displays UNVERIFIED.'],
    limitations: ['CIM ownership discovery includes query time and can miss short-lived processes; independent working-set reads record their full start/end interval.',
      'WebView working set sums include shared pages counted by multiple processes.',
      'Cold n=3; max/median only. Warm n=19; nearest-rank p95 and complete raw rows.',
      'UI max dispatch lag is reported for investigation; it is not attributed to a function.'] };
  try {
    for (const [index, cycles] of fullCycles.entries()) {
      const batch = await batchRun(candidate, path.join(root, `batch-${index + 1}`), cycles, helpers);
      record.batches.push(batch);
      assert.equal(batch.state, 'passed', batch.error ?? batch.cleanup_error ?? batch.evidence_error);
    }
    record.summary = summarize(record.batches);
    record.measurement_complete = true;
    if (baselinePath) {
      const before = validateBaseline(read(baselinePath));
      record.baseline = baselinePath;
      checkAfter(record.summary, before);
    }
    assert.equal(record.summary.gate_violations.length, 0, record.summary.gate_violations.join('; '));
    record.state = 'passed';
  } catch (error) { record.error = error.stack ?? String(error); }
  fs.writeFileSync(path.join(root, 'result.json'), JSON.stringify(record, null, 2));
  console.log(JSON.stringify({ state: record.state, root, summary: record.summary, error: record.error }));
  process.exitCode = record.state === 'passed' ? 0 : 1;
}
if (path.resolve(process.argv[1] ?? '') === fileURLToPath(import.meta.url))
  main().catch((error) => { console.error(error); process.exitCode = 1; });
