// Runtime candidate AC6 smoke: one real-process round trip against an
// isolated copy of a release candidate product root.
//
// The fact is enabled only when scripts/smoke_runtime_candidate.ps1 exports
// VIBEOCR_RUNTIME_CANDIDATE_SMOKE_ROOT (a fresh unique isolation root holding
// the copied candidate at "<root>/candidate") together with the synthetic
// image path; every regular Platform run stays explicitly skipped. Fail
// closed on timeout, non-success terminal state, or an empty recognition
// result. Nothing under the smoke root is deleted: the isolated state is the
// acceptance evidence.
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;
using VibeOCR.Runtime.Contracts.Generated;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;
using Xunit;

namespace VibeOCR.Platform.Tests;

public sealed class RuntimeCandidateSmokeTests
{
    private const string SmokeRootVariable = "VIBEOCR_RUNTIME_CANDIDATE_SMOKE_ROOT";
    private const string SmokeImageVariable = "VIBEOCR_RUNTIME_CANDIDATE_SMOKE_IMAGE";
    private const string ClientItemKey = "synthetic-image";
    private const string ExpectedWord = "VibeOCR";
    private const string ExpectedDigits = "123";

    private static readonly TimeSpan RecognitionTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ObservePollInterval = TimeSpan.FromMilliseconds(250);

    // SkipUnless 静态属性:普通 Platform 运行没有隔离根与合成图片时
    // 明确 Skipped,由脚本注入的环境唯一启用本 smoke。
    public static bool SmokeEnvironmentConfigured =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SmokeRootVariable)) &&
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SmokeImageVariable));

    [Fact(
        Skip = "Runtime candidate smoke 仅由 scripts/smoke_runtime_candidate.ps1 以隔离 "
            + "VIBEOCR_RUNTIME_CANDIDATE_SMOKE_ROOT 与合成图片环境启用。",
        SkipUnless = nameof(SmokeEnvironmentConfigured))]
    public async Task CandidateStartsProductRuntimeAndRecognizesSyntheticImage()
    {
        string smokeRoot = RequireEnvironmentVariable(SmokeRootVariable);
        string imagePath = RequireEnvironmentVariable(SmokeImageVariable);
        if (!Directory.Exists(smokeRoot))
        {
            throw new InvalidOperationException($"隔离 smoke 根不存在: {smokeRoot}");
        }
        if (!File.Exists(imagePath))
        {
            throw new InvalidOperationException($"合成图片不存在: {imagePath}");
        }
        string productRoot = Path.Combine(smokeRoot, "candidate");
        if (!Directory.Exists(productRoot))
        {
            throw new InvalidOperationException($"隔离候选副本缺失: {productRoot}");
        }

        // 与生产 --install-root 相同的解析:候选副本自身是稳定安装根。
        PortableLayout layout = PortableLayout.Resolve(
            Path.Combine(productRoot, "app", "VibeOCR.WinUI.exe"),
            "production",
            installRootOverride: productRoot);
        Assert.Equal(Path.GetFullPath(productRoot), layout.InstallRoot);
        // 一切可变状态必须锚定在隔离副本内;测试不读写用户数据或缓存。
        AssertIsUnder(productRoot, layout.DataRoot, "state root");
        layout.EnsurePortableState();
        Assert.True(File.Exists(layout.ComponentLock), $"缺少组件锁: {layout.ComponentLock}");
        Assert.True(File.Exists(layout.RuntimeManifest), $"缺少运行时清单: {layout.RuntimeManifest}");
        Assert.True(File.Exists(layout.RuntimePython), $"缺少随包 Python：{layout.RuntimePython}");
        AssertIsUnder(productRoot, layout.RuntimePython, "product python");
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(layout.RuntimeManifest));
        bool onDemand = !manifest.RootElement.TryGetProperty("paddle_model_pack", out var pack)
            || pack.ValueKind == JsonValueKind.Null;
        if (onDemand)
            await RunSessionAsync(layout, imagePath, Scenario.EmptyOffline);
        await RunSessionAsync(layout, imagePath, onDemand ? Scenario.FirstDownload : Scenario.Legacy);
        if (onDemand)
        {
            await RunSessionAsync(layout, imagePath, Scenario.CachedOffline);
            // Retain the OCR evidence and give explicit preparation its own cold state.
            Directory.Move(layout.StateRoot, Path.Combine(productRoot, "ocr-evidence"));
            layout.EnsurePortableState();
            await VerifyExplicitPreparationAsync(layout);
        }
    }

    private enum Scenario { Legacy, EmptyOffline, FirstDownload, CachedOffline }

    // Use the same settings route for both providers. Local verification can
    // select the reachable site explicitly, without changing the product default.
    private static string DownloadSource =>
        Environment.GetEnvironmentVariable("VIBEOCR_SMOKE_PADDLE_SOURCE") switch
        {
            null or "" or "huggingface" => "paddleocr-huggingface",
            "modelscope" => "paddleocr-modelscope",
            _ => throw new InvalidOperationException("Unknown smoke model source."),
        };
    private static string OtherSource => DownloadSource == "paddleocr-modelscope"
        ? "paddleocr-huggingface" : "paddleocr-modelscope";

    private static async Task SelectSourceAsync(InferenceHttpClient client, string source, CancellationToken token)
    {
        var current = await client.GetSettingsAsync(token);
        var saved = await client.UpdateSettingsAsync(current with
        {
            DownloadSourceIds = (string[])[source, "mineru-modelscope"],
        }, token);
        Assert.Contains(source, saved.DownloadSourceIds!);
        Assert.Contains("mineru-modelscope", saved.DownloadSourceIds!);
    }

    // This smoke runs alone in a dedicated testhost. Only the launched process
    // inherits the blocked endpoints, and loopback Supervisor traffic stays local.
    private static async Task<ProductRuntimeSession> StartSessionAsync(PortableLayout layout, bool offline, string? proxy = null)
    {
        if (!offline) return await ProductRuntimeSession.StartAsync(layout, TestContext.Current.CancellationToken);
        var overrides = new Dictionary<string, string>
        {
            ["HTTP_PROXY"] = proxy ?? "http://127.0.0.1:1",
            ["HTTPS_PROXY"] = proxy ?? "http://127.0.0.1:1",
            ["NO_PROXY"] = "localhost,127.0.0.1,::1",
            ["HF_HUB_OFFLINE"] = proxy is null ? "1" : "0",
        };
        var original = overrides.Keys.ToDictionary(name => name, name => Environment.GetEnvironmentVariable(name));
        try
        {
            foreach (var pair in overrides) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            return await ProductRuntimeSession.StartAsync(layout, TestContext.Current.CancellationToken);
        }
        finally
        {
            foreach (var pair in original) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }
    }

    private static async Task VerifyExplicitPreparationAsync(PortableLayout layout)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(RecognitionTimeout);
        var token = timeout.Token;
        var preload = new Wire.RuntimePreloadRequest
        {
            Pipelines = (string[])["OCR"],
            RecognitionModes = (Wire.RecognitionModeId[])[Wire.RecognitionModeId.PaddleText],
        };
        // Keep the connection open without forwarding any traffic. The worker
        // must release its lease while the upstream is still blocked.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using (var session = await StartSessionAsync(layout, true, $"http://{listener.LocalEndpoint}"))
        {
            var client = session.Client;
            await SelectSourceAsync(client, DownloadSource, token);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var preparing = client.PreloadRuntimeAsync(preload, cancel.Token);
            var accepted = listener.AcceptTcpClientAsync(token).AsTask();
            if (await Task.WhenAny(preparing, accepted) == preparing)
            {
                await preparing;
                throw new InvalidOperationException("冷缓存未进入下载。");
            }
            using var blocked = await accepted;
            using var progress = CancellationTokenSource.CreateLinkedTokenSource(token);
            progress.CancelAfter(TimeSpan.FromSeconds(15));
            while (true)
            {
                var busy = await client.GetResidencyAsync(progress.Token);
                if (busy.Entries.Any(entry =>
                    entry.Worker?.TryGetValue("model_stage", out var stage) == true &&
                    stage.GetString() == "downloading")) break;
                if (preparing.IsCompleted)
                {
                    await preparing;
                    throw new InvalidOperationException("挂起的下载意外结束。");
                }
                await Task.Delay(ObservePollInterval, progress.Token);
            }
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preparing);
            using var release = CancellationTokenSource.CreateLinkedTokenSource(token);
            release.CancelAfter(TimeSpan.FromSeconds(15));
            while (true)
            {
                var status = await client.GetResidencyAsync(release.Token);
                if (!status.Entries.Any(entry => entry.ResourceId == "paddle" &&
                    (entry.ActiveLeases > 0 || entry.Worker?.ContainsKey("model_stage") == true)))
                {
                    Assert.Contains(status.Entries, e => e.ResourceId == "paddle_text_small" && e.ModelsPrepared is false);
                    break;
                }
                await Task.Delay(ObservePollInterval, release.Token);
            }
        }
        await using var retry = await StartSessionAsync(layout, false);
        await retry.Client.PreloadRuntimeAsync(preload, token);
        var ready = await retry.Client.GetResidencyAsync(token);
        Assert.DoesNotContain(ready.Entries, e => e.ResourceId is "paddle_text_small" or "paddle_text_doc_orientation"
            && e.ModelsPrepared is false);
        Assert.Contains(ready.Entries, e => e.ResourceId == "paddle_text_medium" && e.ModelsPrepared is false);
    }

    private static async Task RunSessionAsync(PortableLayout layout, string imagePath, Scenario scenario)
    {
        IReadOnlySet<string> requiredCapabilities = RuntimeCapabilityRequirements.Read(layout.ComponentLock);
        await using var session = await StartSessionAsync(layout, scenario is Scenario.EmptyOffline or Scenario.CachedOffline);
        InferenceHttpClient inference = session.Client;
        // health 必须是 wire 2,并真实上报组件锁要求的能力集。
        Wire.Health health = await inference.GetHealthAsync(
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpV2Schema.Version, health.SchemaVersion);
        Assert.Equal(RuntimeProtocol.ProtocolVersion, health.ProtocolVersion);
        Assert.True(health.Ready, "Supervisor health 未就绪。");
        Assert.False(health.Draining, "Supervisor health 处于 draining。");
        Assert.Equal(session.InstanceId, health.InstanceId);
        Assert.Subset(
            health.Capabilities.ToHashSet(StringComparer.Ordinal),
            requiredCapabilities.ToHashSet(StringComparer.Ordinal));

        using CancellationTokenSource recognition = CancellationTokenSource
            .CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        recognition.CancelAfter(RecognitionTimeout);
        var preload = new Wire.RuntimePreloadRequest
        {
            Pipelines = (string[])["OCR"],
            RecognitionModes = (Wire.RecognitionModeId[])[Wire.RecognitionModeId.PaddleText],
        };
        if (scenario == Scenario.FirstDownload)
            await SelectSourceAsync(inference, DownloadSource, recognition.Token);
        if (scenario == Scenario.CachedOffline)
        {
            var saved = await inference.GetSettingsAsync(recognition.Token);
            Assert.Contains(DownloadSource, saved.DownloadSourceIds!);
            Assert.Contains("mineru-modelscope", saved.DownloadSourceIds!);
        }
        if (scenario == Scenario.EmptyOffline)
        {
            await SelectSourceAsync(inference, OtherSource, recognition.Token);
            var qr = await session.QrClient.GenerateAsync("VibeOCR 123", "qr", recognition.Token);
            Assert.NotEmpty(Convert.FromBase64String(qr.Base64Png));
            var cold = await inference.GetResidencyAsync(recognition.Token);
            Assert.Contains(cold.Entries, entry => entry.ResourceId == "paddle_text_small" &&
                entry.ModelsPrepared is false);

        }

        byte[] imageBytes = await File.ReadAllBytesAsync(imagePath, recognition.Token);
        var request = new SubmitRequest
        {
            RequestId = $"smoke-{Guid.NewGuid():N}",
            Kind = JobKind.Recognition,
            Priority = JobPriority.Interactive,
            Pipeline = new PipelineSelection { PipelineId = "OCR" },
            Items =
            [
                new SubmitItem
                {
                    ClientItemKey = ClientItemKey,
                    Ordinal = 0,
                    DisplayName = Path.GetFileName(imagePath),
                    Source = new Dictionary<string, JsonElement>
                    {
                        ["type"] = JsonSerializer.SerializeToElement("upload.v1"),
                        ["attachment"] = JsonSerializer.SerializeToElement(ClientItemKey),
                    },
                },
            ],
        };
        var uploads = new Dictionary<string, SubmitUpload>
        {
            [ClientItemKey] = new("image/png", imageBytes),
        };
        if (scenario == Scenario.EmptyOffline)
        {
            // Legacy settings remain readable. Never silently use another site.
            await SelectSourceAsync(inference, "paddleocr-bos", recognition.Token);
            var rejected = await Assert.ThrowsAsync<InferenceClientException>(() =>
                inference.SubmitAsync(request with { RequestId = $"legacy-{Guid.NewGuid():N}" }, uploads, recognition.Token));
            Assert.Equal("paddle_model_source_unsupported", rejected.ReasonCode);
            var preparation = await Assert.ThrowsAsync<InferenceClientException>(() =>
                inference.PreloadRuntimeAsync(preload, recognition.Token));
            Assert.Equal("paddle_model_source_unsupported", preparation.ReasonCode);
            await SelectSourceAsync(inference, OtherSource, recognition.Token);
        }
        JobRef referral = await inference.SubmitAsync(request, uploads, recognition.Token);

        var events = new List<StageEvent>();
        ItemOutcome outcome;
        try
        {
            outcome = await ObserveTerminalOutcomeAsync(inference, referral, events, scenario, recognition.Token);
        }
        catch (OperationCanceledException) when (
            !TestContext.Current.CancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"OCR {scenario} ({DownloadSource}) 任务未在 {RecognitionTimeout} 内完成，阶段 {events.LastOrDefault()?.Stage}。");
        }

        if (scenario == Scenario.EmptyOffline)
        {
            Assert.Equal(ItemState.Failed, outcome.State);
            Assert.Equal("model_preparation_failed", outcome.ErrorDetail["reason"].GetString());
            Assert.DoesNotContain(events, e => e.Stage == "model_ready");
            return;
        }
        Assert.Equal(ItemState.Succeeded, outcome.State);
        if (scenario == Scenario.FirstDownload)
        {
            Assert.Contains(events, e => e.Stage == "model_downloading" &&
                !string.IsNullOrEmpty(e.Detail?["model"].GetString()));
            Assert.Contains(events, e => e.Stage == "model_ready");
        }
        if (scenario == Scenario.CachedOffline)
        {
            Assert.DoesNotContain(events, e => e.Stage == "model_downloading");
        }
        if (scenario is Scenario.FirstDownload or Scenario.CachedOffline)
        {
            await inference.PreloadRuntimeAsync(preload, recognition.Token);
            var cached = await inference.GetResidencyAsync(recognition.Token);
            Assert.DoesNotContain(cached.Entries, entry => entry.ResourceId == "paddle_text_small" &&
                entry.ModelsPrepared is false);
        }
        if (scenario == Scenario.CachedOffline)
        {
            await SelectSourceAsync(inference, OtherSource, recognition.Token);
            var other = await inference.GetResidencyAsync(recognition.Token);
            Assert.Contains(other.Entries, entry => entry.ResourceId == "paddle_text_small" &&
                entry.ModelsPrepared is false);
            await SelectSourceAsync(inference, DownloadSource, recognition.Token);
            var restored = await inference.GetResidencyAsync(recognition.Token);
            Assert.DoesNotContain(restored.Entries, entry => entry.ResourceId == "paddle_text_small" &&
                entry.ModelsPrepared is false);
        }
        IDictionary<string, JsonElement>? payloadValue = outcome.Payload;
        Assert.NotNull(payloadValue);
        IDictionary<string, JsonElement> payload = payloadValue;
        if (!payload.TryGetValue("raw_text", out JsonElement rawTextElement) ||
            rawTextElement.ValueKind != JsonValueKind.String ||
            rawTextElement.GetString() is not { } rawText ||
            string.IsNullOrWhiteSpace(rawText))
        {
            throw new InvalidOperationException("OCR 结果缺少非空 raw_text 字符串,按 fail closed 处理。");
        }
        Assert.Contains(ExpectedWord, rawText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ExpectedDigits, rawText, StringComparison.Ordinal);
        File.WriteAllText(
            Path.Combine(layout.OutputRoot, "runtime-candidate-smoke-raw-text.txt"),
            rawText);
    }

    private static string RequireEnvironmentVariable(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"缺少必需的 smoke 环境变量 {name}。");
        }
        return value;
    }

    private static void AssertIsUnder(string root, string path, string field)
    {
        string fullRoot = Path.GetFullPath(root);
        string fullPath = Path.GetFullPath(path);
        Assert.True(
            fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal),
            $"{field} 未锚定在隔离副本内: {fullPath}");
    }

    /// <summary>
    /// Observes the single-item recognition job until a terminal snapshot with
    /// no pending deltas. Any non-completed terminal state, protocol drift, or
    /// missing outcome fails closed.
    /// </summary>
    private static async Task<ItemOutcome> ObserveTerminalOutcomeAsync(
        InferenceHttpClient inference,
        JobRef referral,
        List<StageEvent> events,
        Scenario scenario,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, string> clientKeyByItemId = referral.Items
            .Where(item => !string.IsNullOrWhiteSpace(item.ItemId))
            .ToDictionary(
                item => item.ItemId,
                item => item.ClientItemKey ?? string.Empty,
                StringComparer.Ordinal);
        ItemOutcome? outcome = null;
        JobState? terminalState = null;
        int afterSequence = 0;
        while (terminalState is null)
        {
            JobUpdate update = await inference.ObserveAsync(
                referral.JobId,
                afterSequence,
                cancellationToken);
            if (!string.Equals(update.Snapshot.JobId, referral.JobId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("观察快照属于另一个任务。");
            }
            if (update.ThroughSequence < afterSequence)
            {
                throw new InvalidOperationException("观察游标回退。");
            }
            events.AddRange(update.Events);
            foreach (ItemOutcome delta in update.Outcomes)
            {
                if (!clientKeyByItemId.TryGetValue(delta.ItemId, out string? clientKey) ||
                    clientKey != ClientItemKey)
                {
                    throw new InvalidOperationException($"OCR 任务返回了未知条目 {delta.ItemId}。");
                }
                if (outcome is not null)
                {
                    throw new InvalidOperationException("OCR 任务返回了重复的条目结果。");
                }
                outcome = delta;
            }

            bool terminal = update.Snapshot.State is
                JobState.Completed or
                JobState.CompletedWithErrors or
                JobState.Cancelled or
                JobState.Failed;
            if (terminal && !update.More)
            {
                terminalState = update.Snapshot.State;
                break;
            }
            if (update.More && update.ThroughSequence <= afterSequence)
            {
                throw new InvalidOperationException("OCR 任务声称还有数据但游标未前进。");
            }
            afterSequence = update.ThroughSequence;
            await Task.Delay(ObservePollInterval, cancellationToken);
        }

        if (terminalState != (scenario == Scenario.EmptyOffline ? JobState.Failed : JobState.Completed))
        {
            string detail = outcome is { ErrorCode: { } code } ? $"({code})" : string.Empty;
            string reason = outcome?.ErrorDetail?.TryGetValue("reason", out var value) is true &&
                value.ValueKind == JsonValueKind.String ? value.GetString() ?? "unknown" : "unknown";
            var lastModel = events.LastOrDefault(e => e.Stage.StartsWith("model_", StringComparison.Ordinal));
            var settings = await inference.GetSettingsAsync(cancellationToken);
            string provider = settings.DownloadSourceIds?.FirstOrDefault(id =>
                id.StartsWith("paddleocr-", StringComparison.Ordinal)) ?? "default";
            // Only emit known diagnostic terms. Native errors may contain local paths or signed URLs.
            string message = outcome?.ErrorDetail?.TryGetValue("message", out var diagnostic) is true &&
                diagnostic.ValueKind == JsonValueKind.String ? diagnostic.GetString() ?? "" : "";
            string[] terms = [
                "Requested provider was not activated", "Requested provider unavailable",
                "worker exited", "deadline exceeded", "response is invalid", "request failed",
                "unsupported", "provider", "DirectML", "CPUExecutionProvider", "Load model",
                "No such file", "File doesn't exist", "cannot find", "path too long", "ONNXRuntimeError",
                "INVALID_ARGUMENT", "INVALID_PROTOBUF", "DLL load failed", "out of memory",
                "bad allocation", "permission denied", "WinError", "PaddleX", "session/model count mismatch",
            ];
            string hints = string.Join(", ", terms.Where(term =>
                message.Contains(term, StringComparison.OrdinalIgnoreCase)));
            throw new InvalidOperationException(
                $"OCR scenario={scenario} provider={provider} stage={lastModel?.Stage ?? "none"} " +
                $"reason={reason} terminal={terminalState}{detail} device={settings.RecognitionDevice} hints=[{hints}]");
        }
        if (outcome is null)
        {
            throw new InvalidOperationException(
                $"OCR 任务终态 {referral.JobId} 未返回任何条目结果。");
        }
        return outcome;
    }
}
