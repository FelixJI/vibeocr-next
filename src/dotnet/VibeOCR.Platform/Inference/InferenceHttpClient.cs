// Phase 7B concrete v2 supervisor client over HttpClient.
//
// Uses the source-generated HttpV2JsonContext for typed (de)serialisation and
// pins the base URL to loopback (defence in depth — the server also enforces
// loopback). All requests carry the Bearer session token.
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using VibeOCR.Contracts.HttpV2;
using VibeOCR.Runtime.Client;
using VibeOCR.Runtime.Contracts.Generated;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;

namespace VibeOCR.Platform.Inference;

/// <summary>
/// HttpClient-based v2 supervisor client for WinUI.
/// </summary>
public sealed class InferenceHttpClient : IInferenceClient
{
    private static readonly JsonSerializerOptions ExportJsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };
    private const int MaxResultAssetBytes = 8 * 1024 * 1024;
    private readonly RuntimeHttpClient _runtime;
    private readonly JsonSerializerOptions _options;
    private readonly PdfSessionHttpClient _pdf;

    /// <summary>
    /// Create a client. The base URL MUST be loopback; the session token is
    /// sent as a Bearer header on every business request.
    /// </summary>
    public InferenceHttpClient(Uri baseUrl, string sessionToken, HttpMessageHandler? handler = null)
    {
        _options = HttpV2JsonContext.Default.Options;
        _runtime = new RuntimeHttpClient(baseUrl, sessionToken, handler);
        // Share one transport and one wire parser for all PDF session calls
        // (contract-shaped in PdfSessionHttpClient) instead of drifting copies.
        _pdf = new PdfSessionHttpClient(_runtime);
    }

    public Uri BaseUrl => _runtime.BaseUrl;

    public async Task<byte[]> FetchResultAssetAsync(
        string jobId, string itemId, string assetId, CancellationToken cancellationToken)
    {
        static string Segment(string value) =>
            !string.IsNullOrWhiteSpace(value) && value.All(character =>
                char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
                ? value : throw new ArgumentException("Invalid result asset identifier.");
        string path = $"/v2/jobs/{Segment(jobId)}/items/{Segment(itemId)}/assets/{Segment(assetId)}";
        return await _runtime.GetAndReadAsync(path, ReadResultAssetAsync, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<byte[]> ReadResultAssetAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        if (response.Content.Headers.ContentType?.MediaType != "image/png" ||
            response.Content.Headers.ContentLength is > MaxResultAssetBytes)
            throw new InvalidDataException("Result asset is not a bounded PNG.");
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var output = new MemoryStream();
        byte[] buffer = new byte[64 * 1024];
        while (true)
        {
            int count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (count == 0) break;
            if (output.Length + count > MaxResultAssetBytes)
                throw new InvalidDataException("Result asset exceeds 8 MiB.");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    public async Task<JobRef> SubmitAsync(
        SubmitRequest request,
        IReadOnlyDictionary<string, SubmitUpload> uploads,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(uploads);
        IReadOnlyDictionary<string, SubmitItem> expected = GetExpectedUploads(request);
        ValidateUploads(expected, uploads);

        using MultipartFormDataContent form = _runtime.CreateMultipartContent(
            HttpV2Json.Serialize(request),
            expected.ToDictionary(
                pair => pair.Key,
                pair =>
                {
                    SubmitUpload upload = uploads[pair.Key];
                    return new RuntimeUpload(
                        pair.Value.DisplayName,
                        // The multipart builder takes the private transport snapshot before PostAsync.
                        upload.Content is byte[] bytes ? bytes : upload.Content.ToArray(),
                        upload.ContentType ?? "application/octet-stream");
                },
                StringComparer.Ordinal));

        try
        {
            using HttpResponseMessage response = await _runtime.PostAsync(
                RuntimeOperationPaths.SubmitJob, form, cancellationToken)
                .ConfigureAwait(false);
            await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
            return await ReadAsync<JobRef>(response, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException error) when (error is
            {
                HttpRequestError: HttpRequestError.ConnectionError,
                InnerException: SocketException { SocketErrorCode: SocketError.ConnectionRefused },
            })
        {
            throw new InferenceClientException(
                HttpV2ErrorCode.BackendUnavailable, "Supervisor refused the job submission connection.", retryable: true);
        }
    }

    public async Task<JobUpdate> ObserveAsync(
        string jobId,
        int afterSequence,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        if (afterSequence < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(afterSequence), afterSequence, "Sequence must be non-negative.");
        }

        string path = RuntimeOperationPaths.ObserveJob.Replace(
            "{job_id}", Uri.EscapeDataString(jobId), StringComparison.Ordinal);
        using HttpResponseMessage response = await _runtime.GetAsync(
            $"{path}?after_sequence={afterSequence}",
            cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<JobUpdate>(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<JobCommandResult> CommandAsync(
        JobCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        using StringContent content = _runtime.CreateJsonContent(command, _options);
        using HttpResponseMessage response = await _runtime.PostAsync(
            RuntimeOperationPaths.CommandJob,
            content,
            cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        using JsonDocument document = await _runtime
            .ReadJsonDocumentAsync(response, cancellationToken)
            .ConfigureAwait(false);
        return ParseCommandResult(command, document.RootElement);
    }

    public async Task<ResidencyStatus> GetResidencyAsync(CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _runtime.GetAsync(
            RuntimeOperationPaths.GetRuntimeResidency, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<ResidencyStatus>(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ResidencyStatus> PreloadRuntimeAsync(
        Wire.RuntimePreloadRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        using StringContent content = _runtime.CreateJsonContent(request);
        using HttpResponseMessage response = await _runtime.PostAsync(
            RuntimeOperationPaths.PreloadRuntime, content, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<ResidencyStatus>(response, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ResidencyStatus> ReleaseRuntimeAsync(
        Wire.RuntimeReleaseRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        using StringContent content = _runtime.CreateJsonContent(request);
        using HttpResponseMessage response = await _runtime.PostAsync(
            RuntimeOperationPaths.ReleaseRuntime, content, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<ResidencyStatus>(response, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<RuntimeStatusSnapshot> GetRuntimeStatusAsync(
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _runtime.GetAsync(
            RuntimeOperationPaths.GetRuntimeStatus, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<RuntimeStatusSnapshot>(response, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<Wire.Health> GetHealthAsync(CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _runtime.GetAsync(
            RuntimeOperationPaths.GetRuntimeHealth, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        try
        {
            using JsonDocument document = await _runtime
                .ReadJsonDocumentAsync(response, cancellationToken)
                .ConfigureAwait(false);
            return document.RootElement.Deserialize<Wire.Health>()
                ?? throw new InferenceClientException(
                    HttpV2ErrorCode.InternalError,
                    "Runtime health returned no payload.",
                    retryable: false);
        }
        catch (JsonException exception)
        {
            throw new InferenceClientException(
                HttpV2ErrorCode.ProtocolMismatch,
                $"Invalid runtime health payload: {exception.Message}",
                retryable: false);
        }
    }

    public async Task<SettingsSnapshot> GetSettingsAsync(CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _runtime.GetAsync(
            RuntimeOperationPaths.GetSettings, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<SettingsSnapshot>(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SettingsSnapshot> UpdateSettingsAsync(
        SettingsSnapshot settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        using StringContent content = _runtime.CreateJsonContent(settings, _options);
        using HttpResponseMessage response = await _runtime.PutAsync(
            RuntimeOperationPaths.PutSettings, content, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<SettingsSnapshot>(response, cancellationToken).ConfigureAwait(false);
    }

    public Task<Wire.TableCellEditResponse> EditTableCellAsync(Wire.TableCellEditRequest request, CancellationToken cancellationToken) =>
        SendTableEditAsync(RuntimeOperationPaths.EditOcrTableCell, request, cancellationToken);

    public Task<Wire.TableCellEditResponse> EditTableCellsAsync(Wire.TableRangeEditRequest request, CancellationToken cancellationToken) =>
        SendTableEditAsync(RuntimeOperationPaths.EditOcrTableCells, request, cancellationToken);

    private async Task<Wire.TableCellEditResponse> SendTableEditAsync<T>(string path, T request, CancellationToken cancellationToken)
    {
        using StringContent content = _runtime.CreateJsonContent(request);
        using HttpResponseMessage response = await _runtime.PostAsync(path, content, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        using JsonDocument document = await _runtime.ReadJsonDocumentAsync(response, cancellationToken).ConfigureAwait(false);
        return document.RootElement.Deserialize<Wire.TableCellEditResponse>()
            ?? throw new InvalidDataException("Runtime returned no edited table result.");
    }

    public async Task<ExportResult> ExportAsync(ExportRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        using StringContent content = _runtime.CreateJsonContent(
            new
            {
                raw_text = request.RawText,
                markdown_text = request.MarkdownText,
                html_text = request.HtmlText,
                output_path = request.OutputPath,
                format = request.Format,
                overwrite = request.Overwrite,
                raw_blocks = request.ContentBlocks ?? [],
                pipeline_type = request.PipelineType,
            }, ExportJsonOptions);
        using HttpResponseMessage response = await _runtime.PostAsync(
            RuntimeOperationPaths.ExportOcr, content, cancellationToken)
            .ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        using JsonDocument doc = await _runtime
            .ReadJsonDocumentAsync(response, cancellationToken)
            .ConfigureAwait(false);
        return new ExportResult(
            doc.RootElement.GetProperty("output_path").GetString() ?? string.Empty,
            doc.RootElement.TryGetProperty("bytes_written", out JsonElement bw) ? bw.GetInt64() : 0,
            doc.RootElement.TryGetProperty("incomplete", out JsonElement incomplete) && incomplete.GetBoolean(),
            doc.RootElement.TryGetProperty("images_missing", out JsonElement missing) ? missing.GetInt32() : 0);
    }

    public async Task WriteImagePdfAsync(IReadOnlyList<string> paths, Stream output, CancellationToken ct)
    {
        using StringContent content = _runtime.CreateJsonContent(new Wire.ImagePdfRequest { Paths = paths });
        using HttpResponseMessage response = await _runtime.PostStreamAsync(
            RuntimeOperationPaths.CreateImagePdf, content, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentType?.MediaType != "application/pdf" ||
            response.Content.Headers.ContentLength is not long size || size is < 12 or > (128L << 20))
            throw new InvalidDataException("Expected a bounded PDF response.");

        // ResponseHeadersRead returns before the body arrives. Bound that phase too,
        // and never promote a partially written file if the connection ends early.
        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        transfer.CancelAfter(TimeSpan.FromMinutes(2));
        CancellationToken token = transfer.Token;
        await using Stream input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[] buffer = new byte[64 * 1024];
        long remaining = size;
        while (remaining > 0)
        {
            int length = (int)Math.Min(remaining, buffer.Length);
            await input.ReadExactlyAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
            if (remaining == size && !buffer.AsSpan(0, 5).SequenceEqual("%PDF-"u8))
                throw new InvalidDataException("Invalid PDF response header.");
            await output.WriteAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
            remaining -= length;
        }
    }

    public Task<PdfSessionOpenResult> OpenPdfSessionAsync(string path, string? password, CancellationToken ct)
        => _pdf.OpenAsync(path, password, ct);

    public Task<byte[]> RenderPdfPageAsync(string sessionId, int page, int size, CancellationToken ct)
        => _pdf.RenderAsync(sessionId, page, size, ct);

    public Task<PdfMutateResult> RotatePdfPagesAsync(string sessionId, int[] pages, int angle, CancellationToken ct)
        => _pdf.RotateAsync(sessionId, pages, angle, ct);

    public Task<PdfMutateResult> DeletePdfPagesAsync(string sessionId, int[] pages, CancellationToken ct)
        => _pdf.DeletePagesAsync(sessionId, pages, ct);

    public Task<PdfMutateResult> InsertPdfBlankAsync(string sessionId, int afterIndex, double width, double height, CancellationToken ct) => _pdf.InsertBlankAsync(sessionId, afterIndex, width, height, ct);
    public Task<PdfMutateResult> InsertPdfFromAsync(string sessionId, string sourcePath, int afterIndex, CancellationToken ct) => _pdf.InsertFromAsync(sessionId, sourcePath, afterIndex, ct);
    public Task<PdfMutateResult> ReorderPdfAsync(string sessionId, int[] newOrder, CancellationToken ct) => _pdf.ReorderAsync(sessionId, newOrder, ct);

    public Task<string> SavePdfAsync(string sessionId, string outputPath, CancellationToken ct)
        => _pdf.SaveAsync(sessionId, outputPath, ct);

    public Task<VibeOCR.Runtime.Contracts.Generated.Wire.PdfDocumentMirror> GetPdfModelAsync(string sessionId, CancellationToken ct) => _pdf.GetModelAsync(sessionId, ct);
    public Task LoadPdfAsync(string sessionId, Action<JsonElement> progress, CancellationToken ct) => _pdf.LoadAsync(sessionId, progress, ct);
    public Task<byte[]> RenderPdfPreviewAsync(string sessionId, int page, int dpi, CancellationToken ct) => _pdf.RenderPreviewAsync(sessionId, page, dpi, ct);
    public Task<Wire.PdfMutationResponse> UpdatePdfBlockTextAsync(string sessionId, Wire.UpdateBlockTextRequest request, CancellationToken ct) => _pdf.UpdateBlockTextAsync(sessionId, request, ct);
    public Task<Wire.PageInspectResponse> InspectPdfPageAsync(string sessionId, int page, CancellationToken ct) => _pdf.InspectPageAsync(sessionId, page, ct);
    public Task<VibeOCR.Runtime.Contracts.Generated.Wire.PdfMutationResponse> AddPdfTextLayersAsync(string sessionId, VibeOCR.Runtime.Contracts.Generated.Wire.BatchAddTextLayerRequest request, CancellationToken ct) => _pdf.AddTextLayersAsync(sessionId, request, ct);
    public Task DeletePdfTextLayersAsync(string sessionId, int[] pages, Action<JsonElement> progress, CancellationToken ct) => _pdf.DeleteTextLayersAsync(sessionId, pages, progress, ct);
    public Task CancelPdfAsync(string sessionId, CancellationToken ct) => _pdf.CancelAsync(sessionId, ct);
    public Task ResetPdfCancelAsync(string sessionId, CancellationToken ct) => _pdf.ResetCancelAsync(sessionId, ct);
    public Task<string> SavePdfOperationAsync(string sessionId, string outputPath, IReadOnlyDictionary<string, JsonElement> settings, bool copyExport, bool rebindTarget, bool overwrite, CancellationToken ct) => _pdf.SaveOperationAsync(sessionId, outputPath, settings, copyExport, rebindTarget, overwrite, ct);
    public Task<string> SavePdfWithSettingsAsync(string sessionId, string outputPath, IReadOnlyDictionary<string, JsonElement> settings, CancellationToken ct) => _pdf.SaveWithSettingsAsync(sessionId, outputPath, settings, ct);
    public Task<string> ExportPdfPagesAsync(string sessionId, string outputPath, IReadOnlyDictionary<string, JsonElement> settings, IReadOnlyList<int> pages, CancellationToken ct)
        => _pdf.ExportPagesAsync(sessionId, outputPath, settings, pages, ct);

    public Task LoadPdfDemandAsync(string sessionId, Wire.PdfDemandLoadRequest request, Action<JsonElement> progress, CancellationToken ct) =>
        _pdf.LoadDemandAsync(sessionId, request, progress, ct);
    public Task<byte[]> RenderPdfThumbnailDemandAsync(string sessionId, Wire.RenderThumbnailRequest request, CancellationToken ct) =>
        _pdf.RenderThumbnailDemandAsync(sessionId, request, ct);
    public Task<byte[]> RenderPdfPreviewDemandAsync(string sessionId, Wire.RenderPreviewRequest request, CancellationToken ct) =>
        _pdf.RenderPreviewDemandAsync(sessionId, request, ct);
    public Task<Wire.PageInspectResponse> InspectPdfPageDemandAsync(string sessionId, Wire.PageInspectRequest request, CancellationToken ct) =>
        _pdf.InspectPageDemandAsync(sessionId, request, ct);
    public Task CancelPdfReadsAsync(string sessionId, Wire.PdfReadCancelRequest request, CancellationToken ct) =>
        _pdf.CancelReadsAsync(sessionId, request, ct);

    public Task ClosePdfSessionAsync(string sessionId, CancellationToken ct)
        => _pdf.CloseAsync(sessionId, ct);

    public async ValueTask DisposeAsync()
    {
        await _runtime.DisposeAsync().ConfigureAwait(false);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await _runtime.EnsureSuccessAsync(response, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RuntimeClientException exc)
        {
            throw new InferenceClientException(
                exc.Code, exc.Message, exc.Retryable, exc.Detail);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        JsonTypeInfo<T> typeInfo = (JsonTypeInfo<T>)_options.GetTypeInfo(typeof(T));
        try
        {
            return await _runtime
                .ReadJsonAsync(response, typeInfo, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RuntimeClientException exc)
        {
            throw new InferenceClientException(
                exc.Code, exc.Message, exc.Retryable, exc.Detail);
        }
        catch (JsonException)
        {
            throw new InferenceClientException(
                HttpV2ErrorCode.AdapterProtocolViolation, "Runtime API returned invalid JSON.", retryable: false);
        }
    }

    private static IReadOnlyDictionary<string, SubmitItem> GetExpectedUploads(SubmitRequest request)
    {
        var expected = new Dictionary<string, SubmitItem>(StringComparer.Ordinal);
        foreach (SubmitItem item in request.Items)
        {
            if (!item.Source.TryGetValue("type", out JsonElement sourceType)
                || sourceType.ValueKind != JsonValueKind.String
                || sourceType.GetString() != "upload.v1")
            {
                continue;
            }

            if (!item.Source.TryGetValue("attachment", out JsonElement attachmentElement)
                || attachmentElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(attachmentElement.GetString()))
            {
                throw new ArgumentException(
                    $"Upload item '{item.ClientItemKey}' must name a non-empty attachment.",
                    nameof(request));
            }

            string attachment = attachmentElement.GetString()!;
            if (!expected.TryAdd(attachment, item))
            {
                throw new ArgumentException(
                    $"Attachment '{attachment}' is referenced more than once.",
                    nameof(request));
            }
        }

        return expected;
    }

    private static void ValidateUploads(
        IReadOnlyDictionary<string, SubmitItem> expected,
        IReadOnlyDictionary<string, SubmitUpload> uploads)
    {
        if (expected.Count != uploads.Count
            || expected.Keys.Any(key => !uploads.ContainsKey(key)))
        {
            throw new ArgumentException(
                "Uploads must exactly match the manifest's upload attachments.",
                nameof(uploads));
        }

        foreach ((string attachment, SubmitUpload? upload) in uploads)
        {
            if (string.IsNullOrWhiteSpace(attachment) || upload is null)
            {
                throw new ArgumentException(
                    "Upload attachment names and values must be non-empty.",
                    nameof(uploads));
            }
        }
    }

    private static JobCommandResult ParseCommandResult(
        JobCommand command,
        JsonElement root)
    {
        try
        {
            string commandId = root.GetProperty("command_id").GetString()
                ?? throw new JsonException("command_id must be a string.");
            string kind = root.GetProperty("kind").GetString()
                ?? throw new JsonException("kind must be a string.");
            if (!string.Equals(commandId, command.CommandId, StringComparison.Ordinal)
                || !string.Equals(kind, CommandKindWireName(command.Kind), StringComparison.Ordinal))
            {
                throw new JsonException("Command response does not match its request.");
            }

            CancelMode? cancelMode = null;
            if (root.TryGetProperty("cancel_mode", out JsonElement cancelElement)
                && cancelElement.ValueKind != JsonValueKind.Null)
            {
                cancelMode = cancelElement.GetString() switch
                {
                    "queued_only" => Contracts.HttpV2.CancelMode.QueuedOnly,
                    "cooperative" => Contracts.HttpV2.CancelMode.Cooperative,
                    "forced" => Contracts.HttpV2.CancelMode.Forced,
                    _ => throw new JsonException("Unknown cancel_mode."),
                };
            }

            JobRef? jobRef = null;
            if (root.TryGetProperty("job_ref", out JsonElement jobRefElement)
                && jobRefElement.ValueKind != JsonValueKind.Null)
            {
                jobRef = HttpV2Json.Deserialize<JobRef>(jobRefElement.GetRawText())
                    ?? throw new JsonException("job_ref must be an object.");
            }

            bool shapeIsValid = command.Kind switch
            {
                JobCommandKind.Cancel => cancelMode is not null && jobRef is null,
                JobCommandKind.Retry => cancelMode is null && jobRef is not null,
                JobCommandKind.Forget => cancelMode is null && jobRef is null,
                _ => false,
            };
            if (!shapeIsValid)
            {
                throw new JsonException(
                    $"Command result payload does not match '{CommandKindWireName(command.Kind)}'.");
            }

            return new JobCommandResult(commandId, command.Kind, cancelMode, jobRef);
        }
        catch (JsonException exception)
        {
            throw new InferenceClientException(
                HttpV2ErrorCode.InternalError,
                $"Invalid command response: {exception.Message}",
                retryable: false);
        }
    }

    private static string CommandKindWireName(JobCommandKind kind) => kind switch
    {
        JobCommandKind.Cancel => "cancel",
        JobCommandKind.Retry => "retry",
        JobCommandKind.Forget => "forget",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown command kind."),
    };

}
