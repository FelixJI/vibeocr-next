using System.Text.Json;
using VibeOCR.App.Services;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;

namespace VibeOCR.App.Inference;

/// <summary>
/// One upload in a logical recognition job. <see cref="ClientItemKey"/> is
/// stable UI identity; transport attachment names and server item ids stay
/// hidden inside <see cref="InferenceJobRunner"/>.
/// </summary>
internal sealed record InferenceUploadInput(
    string ClientItemKey,
    string DisplayName,
    string? ContentType,
    IReadOnlyList<byte> Content);

/// <summary>A terminal job snapshot plus outcomes keyed by UI-owned identity.</summary>
internal sealed record InferenceJobRun(
    JobSnapshot Snapshot,
    IReadOnlyDictionary<string, ItemOutcome> OutcomesByClientItemKey);

internal sealed class RecognitionJobOwnershipException(string requestId, string? jobId, Exception cause)
    : Exception(jobId is null
        ? $"无法确认识别请求是否已受理（请求 {requestId}）"
        : $"作业 {jobId} 的取消结果未确认（请求 {requestId}）", cause)
{
    public string RequestId { get; } = requestId;
    public string? JobId { get; } = jobId;
}

/// <summary>
/// Deep App-side module for the generic inference job lifecycle.
///
/// It creates one logical recognition manifest, atomically observes snapshot,
/// events and outcome deltas, aligns server item ids back to client item keys,
/// and propagates cancellation through the generic command seam.
/// </summary>
internal sealed class InferenceJobRunner(
    IInferenceClient inference,
    Func<CancellationToken, Task>? idleDelay = null,
    TimeSpan? cancellationSettlementTimeout = null)
{
    public async Task<InferenceJobRun> RunRecognitionAsync(
        string pipelineId,
        JobPriority priority,
        IReadOnlyList<InferenceUploadInput> inputs,
        IReadOnlyDictionary<string, JsonElement>? options,
        CancellationToken cancellationToken = default,
        OcrEngine? engine = null,
        MineruConfig? mineru = null,
        bool settleOnCancellation = false,
        Action<JobSnapshot>? progress = null,
        Action<JobRef>? submitted = null,
        Action<JobSnapshot>? terminalObserved = null,
        Action<string, ItemOutcome>? outcomeObserved = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipelineId);
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0)
        {
            throw new ArgumentException("A logical job must contain at least one input.", nameof(inputs));
        }

        EnsureUniqueClientKeys(inputs);
        var submitItems = new SubmitItem[inputs.Count];
        var uploads = new Dictionary<string, SubmitUpload>(inputs.Count, StringComparer.Ordinal);
        for (int ordinal = 0; ordinal < inputs.Count; ordinal++)
        {
            InferenceUploadInput input = inputs[ordinal];
            string attachment = $"input-{ordinal}";
            submitItems[ordinal] = new SubmitItem
            {
                ClientItemKey = input.ClientItemKey,
                Ordinal = ordinal,
                DisplayName = input.DisplayName,
                Source = new Dictionary<string, JsonElement>
                {
                    ["type"] = JsonSerializer.SerializeToElement("upload.v1"),
                    ["attachment"] = JsonSerializer.SerializeToElement(attachment),
                },
            };
            uploads.Add(attachment, new SubmitUpload(input.ContentType, input.Content));
        }

        var request = new SubmitRequest
        {
            RequestId = Guid.NewGuid().ToString("N"),
            Kind = pipelineId == "MinerU" ? JobKind.MineruParse : JobKind.Recognition,
            Priority = priority,
            Pipeline = new PipelineSelection
            {
                PipelineId = pipelineId,
                Options = options is null
                    ? new Dictionary<string, JsonElement>()
                    : new Dictionary<string, JsonElement>(options, StringComparer.Ordinal),
                // Task-level engine override; only the plain-text OCR pipeline
                // accepts it and null omits the wire field (Backend default).
                Engine = engine,
                // Typed MinerU 4 configuration (ocr.mineru-config.v1); null
                // omits the wire field and keeps the legacy payload shape.
                Mineru = mineru,
            },
            Items = submitItems,
        };

        JobRef? job = null;
        try
        {
            job = await SubmitOwnedAsync(request, uploads, cancellationToken);
            submitted?.Invoke(job);
            cancellationToken.ThrowIfCancellationRequested();
            return await ObserveUntilTerminalAsync(job, inputs, progress, terminalObserved, outcomeObserved, cancellationToken);
        }
        catch (Exception error) when (job is not null &&
            (error is OperationCanceledException { InnerException: not TimeoutException } || (cancellationToken.IsCancellationRequested &&
                (IsUnconfirmedTransport(error) || error is InferenceClientException))))
        {
            using var settlement = new CancellationTokenSource(
                cancellationSettlementTimeout ?? (settleOnCancellation
                    ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(15)));
            Exception? commandFailure = await RequestCancellationAsync(job.JobId, settlement.Token);
            InferenceJobRun run;
            try
            {
                run = await ObserveUntilTerminalAsync(job, inputs, null, terminalObserved, outcomeObserved, settlement.Token);
            }
            catch (Exception observationFailure) when (IsUnconfirmedTransport(observationFailure) ||
                observationFailure is InferenceClientException)
            {
                throw UnconfirmedOwnership(request.RequestId, job.JobId, commandFailure is null
                    ? observationFailure : new AggregateException(commandFailure, observationFailure));
            }
            // PDF holds the document gate through settlement and skips all writes for this run.
            if (settleOnCancellation)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            return run;
        }
    }

    private async Task<InferenceJobRun> ObserveUntilTerminalAsync(
        JobRef job,
        IReadOnlyList<InferenceUploadInput> inputs,
        Action<JobSnapshot>? progress,
        Action<JobSnapshot>? terminalObserved,
        Action<string, ItemOutcome>? outcomeObserved,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, string> clientKeyByItemId = ValidateAndIndexJobRef(job, inputs);
        var outcomes = new Dictionary<string, ItemOutcome>(StringComparer.Ordinal);
        int afterSequence = 0;
        JobSnapshot? previous = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JobUpdate update = await inference.ObserveAsync(job.JobId, afterSequence, cancellationToken);
            ValidateUpdate(job, afterSequence, update);
            bool terminal = IsTerminal(update.Snapshot.State);
            if (terminal && !update.More)
                terminalObserved?.Invoke(update.Snapshot);
            progress?.Invoke(update.Snapshot);
            AccumulateOutcomes(clientKeyByItemId, outcomes, update.Outcomes, outcomeObserved);

            if (terminal && !update.More)
            {
                if (outcomes.Count != inputs.Count)
                {
                    throw ProtocolViolation(
                        $"Terminal job '{job.JobId}' returned {outcomes.Count} outcomes "
                        + $"for {inputs.Count} submitted items.");
                }
                return new InferenceJobRun(update.Snapshot, outcomes);
            }

            if (!terminal && !update.More && update.ThroughSequence == afterSequence &&
                update.Events.Count == 0 && update.Outcomes.Count == 0 && previous is not null &&
                previous.State == update.Snapshot.State && previous.Stage == update.Snapshot.Stage &&
                previous.ProgressCurrent == update.Snapshot.ProgressCurrent &&
                previous.ProgressTotal == update.Snapshot.ProgressTotal &&
                previous.Summary == update.Snapshot.Summary)
            {
                await (idleDelay?.Invoke(cancellationToken) ?? Task.Delay(100, cancellationToken));
            }
            previous = update.Snapshot;
            afterSequence = update.ThroughSequence;
        }
    }

    private async Task<JobRef> SubmitOwnedAsync(
        SubmitRequest request,
        IReadOnlyDictionary<string, SubmitUpload> uploads,
        CancellationToken cancellationToken)
    {
        var deferred = inference as DeferredInferenceClient;
        if (deferred is not null)
            await deferred.WaitForSubmitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // The transport timeout bounds receipt ownership once the request starts.
        try
        {
            JobRef job = deferred is null
                ? await inference.SubmitAsync(request, uploads, CancellationToken.None)
                : await deferred.SubmitAttachedAsync(request, uploads, CancellationToken.None);
            if (job is null || string.IsNullOrWhiteSpace(job.JobId))
                throw new InferenceClientException(HttpV2ErrorCode.AdapterProtocolViolation,
                    "Job receipt did not contain a job id.", retryable: false);
            return job;
        }
        catch (Exception error) when (IsUnconfirmedTransport(error) || error is InferenceClientException
            { Code: HttpV2ErrorCode.AdapterProtocolViolation or HttpV2ErrorCode.InternalError })
        {
            throw UnconfirmedOwnership(request.RequestId, jobId: null, error);
        }
    }

    private async Task<Exception?> RequestCancellationAsync(string jobId, CancellationToken cancellationToken)
    {
        try
        {
            var command = new JobCommand
            {
                CommandId = Guid.NewGuid().ToString("N"),
                Kind = JobCommandKind.Cancel,
                JobId = jobId,
            };
            if (inference is DeferredInferenceClient deferred)
                await deferred.CommandAttachedAsync(command, cancellationToken);
            else
                await inference.CommandAsync(command, cancellationToken);
            return null;
        }
        catch (InferenceClientException error) when (error.Code == HttpV2ErrorCode.JobNotCancellable)
        {
            return null;
        }
        catch (Exception error) when (IsUnconfirmedTransport(error) || error is InferenceClientException)
        {
            return error;
        }
    }

    private static bool IsUnconfirmedTransport(Exception error) =>
        error is HttpRequestException or IOException or OperationCanceledException or TimeoutException
            or JsonException or ObjectDisposedException or InferenceClientNotAttachedException;

    private static RecognitionJobOwnershipException UnconfirmedOwnership(string requestId, string? jobId, Exception cause)
    {
        var error = new RecognitionJobOwnershipException(requestId, jobId, cause);
        AppLog.Warn(error.Message);
        return error;
    }

    private static void EnsureUniqueClientKeys(IReadOnlyList<InferenceUploadInput> inputs)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (InferenceUploadInput input in inputs)
        {
            if (string.IsNullOrWhiteSpace(input.ClientItemKey) || !keys.Add(input.ClientItemKey))
            {
                throw new ArgumentException(
                    "Client item keys must be non-empty and unique.",
                    nameof(inputs));
            }
        }
    }

    private static IReadOnlyDictionary<string, string> ValidateAndIndexJobRef(
        JobRef job,
        IReadOnlyList<InferenceUploadInput> inputs)
    {
        if (job.Items is null)
            throw ProtocolViolation("JobRef did not contain item mappings.");
        if (job.Items.Count != inputs.Count)
        {
            throw ProtocolViolation(
                $"JobRef returned {job.Items.Count} item mappings for {inputs.Count} inputs.");
        }

        var expectedKeys = inputs
            .Select(input => input.ClientItemKey)
            .ToHashSet(StringComparer.Ordinal);
        var clientKeyByItemId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JobItem item in job.Items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.ItemId)
                || string.IsNullOrWhiteSpace(item.ClientItemKey)
                || !expectedKeys.Remove(item.ClientItemKey)
                || !clientKeyByItemId.TryAdd(item.ItemId, item.ClientItemKey))
            {
                throw ProtocolViolation("JobRef contains an invalid or duplicate item mapping.");
            }
        }

        if (expectedKeys.Count != 0)
        {
            throw ProtocolViolation("JobRef omitted one or more submitted client item keys.");
        }

        return clientKeyByItemId;
    }

    private static void ValidateUpdate(JobRef job, int afterSequence, JobUpdate update)
    {
        if (update?.Snapshot is null || update.Events is null || update.Outcomes is null)
            throw ProtocolViolation("Observed update did not contain a snapshot, events and outcomes.");

        if (!string.Equals(update.Snapshot.JobId, job.JobId, StringComparison.Ordinal) ||
            (job.InstanceId is not null && update.Snapshot.InstanceId != job.InstanceId))
        {
            throw ProtocolViolation("Observed snapshot belongs to a different job.");
        }

        if (update.ThroughSequence < afterSequence)
        {
            throw ProtocolViolation("Observed sequence moved backwards.");
        }

        if (update.More && update.ThroughSequence == afterSequence)
        {
            throw ProtocolViolation(
                $"Job '{job.JobId}' reported more data without advancing its sequence.");
        }
    }

    private static void AccumulateOutcomes(
        IReadOnlyDictionary<string, string> clientKeyByItemId,
        IDictionary<string, ItemOutcome> outcomes,
        IReadOnlyList<ItemOutcome> additions,
        Action<string, ItemOutcome>? outcomeObserved)
    {
        foreach (ItemOutcome outcome in additions)
        {
            if (outcome is null || string.IsNullOrWhiteSpace(outcome.ItemId) ||
                outcome.State is not (ItemState.Succeeded or ItemState.Failed or ItemState.Cancelled) ||
                (outcome.State == ItemState.Succeeded && outcome.Payload is null))
                throw ProtocolViolation("Observed update contains an invalid item outcome.");

            if (!clientKeyByItemId.TryGetValue(outcome.ItemId, out string? clientKey))
            {
                throw ProtocolViolation(
                    $"Outcome references unknown server item id '{outcome.ItemId}'.");
            }

            if (!outcomes.TryAdd(clientKey, outcome))
            {
                throw ProtocolViolation(
                    $"Job returned more than one terminal outcome for client item '{clientKey}'.");
            }
            outcomeObserved?.Invoke(clientKey, outcome);
        }
    }

    internal static bool IsTerminal(JobState state) => state is
        JobState.Completed
        or JobState.CompletedWithErrors
        or JobState.Cancelled
        or JobState.Failed;

    private static InferenceClientException ProtocolViolation(string message) =>
        new(HttpV2ErrorCode.ProtocolMismatch, message, retryable: false);
}

internal static class RecognitionOutcomeMapper
{
    private const string VlVulkanUnavailable = "vl_vulkan_unavailable";

    public static string? ModelProgress(JobSnapshot snapshot) => snapshot.Stage?.Split(':', 2) switch
    {
        ["model_preparing", string model] => $"正在准备模型 {model}",
        ["model_downloading", string model] => $"正在下载模型 {model}",
        ["model_ready", _] => "模型已就绪，正在识别",
        _ => null,
    };

    private static string? VlFailure(string? reason) => reason switch
    {
        "vl_projector_unavailable" => "VL 视觉投影文件（mmproj）缺失或校验失败，请在设置中重新准备 VL 区域识别模型。",
        "vl_model_not_prepared" => "VL 模型、视觉投影文件（mmproj）或模板未就绪，请检查模型来源和网络，并在设置中重新准备 VL 区域识别模型。",
        "vl_vulkan_start_failed" => "VL 无法在 Vulkan 上启动，请检查显存和驱动，或在设置中改用 CPU。",
        _ => null,
    };

    public static string? DeviceFailure(InferenceClientException error) =>
        error.Code == HttpV2ErrorCode.ValidationError &&
        (StringValue(error.Detail, "reason") == VlVulkanUnavailable || error.ReasonCode == VlVulkanUnavailable)
            ? VlRegionPreference.VulkanUnavailableMessage
            : VlFailure(error.ReasonCode ?? StringValue(error.Detail, "reason"));

    public static string? SourceFailure(InferenceClientException error) =>
        error.ReasonCode == "paddle_model_source_unsupported"
            ? "当前模型来源不支持 PaddleOCR，请在设置的“模型来源”中选择 ModelScope 或 Hugging Face。"
            : null;

    public static string? ModelFailure(ItemOutcome outcome) =>
        outcome.ErrorDetail?.TryGetValue("reason", out JsonElement reason) == true &&
        reason.ValueKind == JsonValueKind.String ? reason.GetString() switch
        {
            VlVulkanUnavailable when outcome.ErrorCode == "VALIDATION_ERROR" => VlRegionPreference.VulkanUnavailableMessage,
            "model_preparation_failed" => "模型未准备好，请检查网络、模型来源和磁盘空间后重试。",
            "local_models_not_prepared" => "本地模型未准备，请先在识别页面显式运行 Paddle OCR，或在设置中准备默认文字模型。",
            _ => VlFailure(reason.GetString()),
        } : null;

    public static RecognizeResponse ToResponse(ItemOutcome outcome, string pipeline)
    {
        if (outcome.State is not ItemState.Succeeded || outcome.Payload is null)
        {
            throw new InvalidOperationException("Only successful outcomes contain recognition results.");
        }

        IDictionary<string, JsonElement> payload = outcome.Payload;
        string rawText = StringValue(payload, "raw_text")
            ?? StringValue(payload, "text")
            ?? string.Empty;
        return new RecognizeResponse
        {
            Text = rawText,
            RawText = rawText,
            MarkdownText = StringValue(payload, "markdown_text"),
            HtmlText = StringValue(payload, "html_text"),
            RawBlocks = ArrayValue(payload, "text_blocks"),
            PreprocAngle = payload.TryGetValue("preproc_angle", out JsonElement angle) && angle.ValueKind == JsonValueKind.Number && angle.TryGetInt32(out int degrees) ? degrees : null,
            DocOrientationAngle = payload.TryGetValue("doc_orientation_angle", out JsonElement orientation) && orientation.ValueKind == JsonValueKind.Number && orientation.TryGetInt32(out int actualAngle) ? actualAngle : null,
            ContentBlocks = ArrayValue(payload, "content_list"),
            // 字段存在性即语义：存在但非 Object（null/畸形）不得降为缺省，
            // 宿主据此禁止 angle0 原图回退。
            ReferenceImage = payload.TryGetValue("reference_image", out JsonElement reference) ? reference.Clone() : null,
            Pipeline = StringValue(payload, "pipeline_type") ?? pipeline,
        };
    }

    private static string? StringValue(
        IDictionary<string, JsonElement> payload,
        string key) =>
        payload.TryGetValue(key, out JsonElement value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static JsonElement[]? ArrayValue(
        IDictionary<string, JsonElement> payload,
        string key) =>
        payload.TryGetValue(key, out JsonElement value)
        && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(element => element.Clone()).ToArray()
            : null;
}
