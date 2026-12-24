using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Microsoft.Windows.Storage.Pickers;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;

namespace VibeOCR.App.Features.Recognition;

public enum ResultCopyFormat { Rich, Markdown, Plain }
public enum ResultExportFormat { Docx, Html, Markdown, Text, Xlsx, XlsxNumeric }
public sealed record RecognitionResultContent(string RawText, string MarkdownText, string HtmlText, System.Text.Json.JsonElement[] RawBlocks, System.Text.Json.JsonElement[]? ContentBlocks = null);
public sealed class ClipboardBusyException(Exception? inner = null) : Exception("The clipboard is busy.", inner);

public interface IResultActionPlatform
{
    Task WriteClipboardAsync(RecognitionResultContent result, ResultCopyFormat format, CancellationToken cancellationToken);
    Task<string?> PickExportPathAsync(ResultExportFormat format, CancellationToken cancellationToken);
    Task<bool> ConfirmOverwriteAsync(string path, CancellationToken cancellationToken);
}

public sealed class ResultActions(IInferenceClient inference, IResultActionPlatform platform, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private RecognitionResultContent? _result;
    private string? _exportPipelineType;
    public bool HasResult => _result is not null;
    public bool HasTable { get; private set; }
    // 版面文字的保留规则随识别结果传递，不能从当前选择的模式推断。
    internal static string? LayoutPipeline(RecognizeResponse result) =>
        result.Pipeline is "PP-StructureV3" or RecognitionModeCatalog.VlDocumentPipeline ? result.Pipeline : null;

    public void SetResult(RecognizeResponse response, string? exportPipelineType = null)
    {
        _result = new(response.RawText ?? response.Text, response.MarkdownText ?? response.Text, response.HtmlText ?? response.Text, response.RawBlocks ?? [], response.ContentBlocks ?? []);
        _exportPipelineType = exportPipelineType ?? LayoutPipeline(response);
        // 只在结果更替时判断一次，发布工作台状态时不重复解析整表。
        HasTable = response.ContentBlocks?.Any(block =>
            block.ValueKind == JsonValueKind.Object &&
            block.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
            type.ValueEquals("table") && block.TryGetProperty("table", out var table) &&
            table.ValueKind == JsonValueKind.Object && table.TryGetProperty("cells", out var cells) &&
            cells.ValueKind == JsonValueKind.Array && cells.GetArrayLength() > 0) is true;
    }

    public async Task CopyAsync(ResultCopyFormat format, CancellationToken cancellationToken)
    {
        RecognitionResultContent result = _result ?? throw new InvalidOperationException("No OCR result is available.");
        for (int attempt = 0; ; attempt++)
        {
            try { await platform.WriteClipboardAsync(result, format, cancellationToken); return; }
            catch (ClipboardBusyException) when (attempt < 4) { await _delay(TimeSpan.FromMilliseconds(40 * (attempt + 1)), cancellationToken); }
        }
    }

    public async Task<ExportResult?> ExportAsync(ResultExportFormat format, CancellationToken cancellationToken,
      string? rawTextOverride = null, string? markdownTextOverride = null, Func<bool>? stillCurrent = null)
    {
        RecognitionResultContent result = _result ?? throw new InvalidOperationException("No OCR result is available.");
        if (rawTextOverride is not null)
        {
            // 模式化导出：纯文本行结果按选定排版模式重建 raw/markdown；
            // 其余字段（html/结构块）保持权威结果不变。
            result = result with
            {
                RawText = rawTextOverride, MarkdownText = markdownTextOverride ?? rawTextOverride,
                HtmlText = "<pre>" + System.Net.WebUtility.HtmlEncode(rawTextOverride) + "</pre>",
            };
        }
        string? path = await platform.PickExportPathAsync(format, cancellationToken);
        if (path is null) return null;
        bool existed = File.Exists(path);
        // 选择器 await 期间权威结果被替换时，写盘前拒绝导出旧内容。
        if (stillCurrent is not null && !stillCurrent())
            throw new InvalidOperationException("The recognition result changed while exporting.");
        // Windows FileSavePicker 在目标已存在时自带“替换/取消”确认对话
        // 框；用户在此确认后 existed 标志即运行时覆盖意图，宿主不再叠加
        // 第二层确认（也不会静默跳过确认）。
        if (existed && !await platform.ConfirmOverwriteAsync(path, cancellationToken)) return null;
        cancellationToken.ThrowIfCancellationRequested();
        if (stillCurrent is not null && !stillCurrent())
            throw new InvalidOperationException("The recognition result changed while exporting.");
        string fmt = format switch
        {
            ResultExportFormat.Docx => "docx",
            ResultExportFormat.Html => "html",
            ResultExportFormat.Markdown => "markdown",
            ResultExportFormat.Xlsx => "xlsx",
            ResultExportFormat.XlsxNumeric => "xlsx_numeric",
            _ => "txt",
        };
        return await inference.ExportAsync(new ExportRequest(
            result.RawText, result.MarkdownText, result.HtmlText, path, fmt, existed, result.ContentBlocks, _exportPipelineType), cancellationToken);
    }
}

public sealed class WindowsResultActionPlatform(Func<nint> windowHandle) : IResultActionPlatform
{
    public async Task WriteClipboardAsync(RecognitionResultContent result, ResultCopyFormat format, CancellationToken cancellationToken)
    {
        DataPackage package = new();
        switch (format)
        {
            case ResultCopyFormat.Rich:
                package.SetText(result.MarkdownText);
                break;
            case ResultCopyFormat.Markdown:
                package.SetText(result.MarkdownText);
                break;
            default:
                package.SetText(result.RawText);
                break;
        }
        try { Clipboard.SetContent(package); Clipboard.Flush(); }
        catch (Exception ex) when (ex.HResult == -2147221036 || ex.HResult == unchecked((int)0x800401D6))
        { throw new ClipboardBusyException(ex); }
    }

    public async Task<string?> PickExportPathAsync(ResultExportFormat format, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string ext = format switch
        {
            ResultExportFormat.Docx => ".docx",
            ResultExportFormat.Html => ".html",
            ResultExportFormat.Markdown => ".md",
            ResultExportFormat.Xlsx or ResultExportFormat.XlsxNumeric => ".xlsx",
            _ => ".txt",
        };
        FileSavePicker picker = new(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(windowHandle())) { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, SuggestedFileName = "ocr-result" };
        picker.FileTypeChoices.Add("Export", [ext]);
        // App SDK 选择器只返回路径，结果过期或取消时不会留下空占位文件。
        return await picker.PickSaveFileAsync() is { } file ? file.Path : null;
    }

    public Task<bool> ConfirmOverwriteAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(true);
    }
}
