using VibeOCR.Contracts.HttpV2;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace VibeOCR.App.Features.Batch;

public interface IBatchFileSource
{
    Task<IReadOnlyList<string>> PickFilesAsync(CancellationToken cancellationToken);
    Task<(byte[] Data, string MediaType)> ReadAsync(string path, CancellationToken cancellationToken);
}

public sealed class BatchFileSource(Func<nint> windowHandle) : IBatchFileSource
{
    private const long MaximumInputBytes = 256L << 20;

    public async Task<IReadOnlyList<string>> PickFilesAsync(CancellationToken cancellationToken)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary, ViewMode = PickerViewMode.Thumbnail };
        foreach (string extension in BatchCommands.Extensions) picker.FileTypeFilter.Add(extension);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, windowHandle());
        IReadOnlyList<StorageFile> files = await picker.PickMultipleFilesAsync();
        cancellationToken.ThrowIfCancellationRequested();
        return files.Select(file => file.Path).ToArray();
    }

    public async Task<(byte[] Data, string MediaType)> ReadAsync(string path, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("Batch input was not found.", path);
        if (info.Length > MaximumInputBytes) throw new InvalidDataException("Batch input exceeds 256 MiB.");
        byte[] data = await File.ReadAllBytesAsync(info.FullName, cancellationToken);
        return (data, BatchCommands.MediaType(info.Extension));
    }
}

/// <summary>
/// 批量输入的扩展名与 MIME，与 Runtime 共享 MIME 映射
/// （documents/utils/mime_types.py）对齐：图片全集 + PDF/Office 文档。
/// 映射外格式（csv/odt/epub 等 MinerU 官方支持的输入）会在 MinerU
/// 上传边界被拒绝；扩充需先扩展共享 MIME 契约与 MinerU 服务路由。
/// </summary>
public static class BatchCommands
{
    private const string MineruPipeline = "MinerU";

    public static IReadOnlyList<string> Extensions => QueuedFile.Extensions;

    public static string MediaType(string extension) => QueuedFile.MediaType(extension);

    /// <summary>
    /// 提交冻结点的按文件输入门禁：返回 null 表示可提交，否则返回带
    /// UNSUPPORTED_INPUT_KIND 前缀的拒绝原因。mineruPageRange 仅对
    /// 原生 Office 生效（不支持非整篇范围）。
    /// </summary>
    internal static string? DescribeInputRejection(
        BatchItemViewModel item,
        string pipeline,
        MineruTier? effectiveMineruTier,
        string? mineruPageRange = null)
    {
        if (item.Kind == QueuedFileKind.Unsupported)
            return $"UNSUPPORTED_INPUT_KIND: 不支持 {Path.GetExtension(item.Name)} 格式，请添加图片、PDF、Word、Excel 或 PowerPoint 文档。";
        if (item.Kind != QueuedFileKind.Office) return null;
        if (pipeline != MineruPipeline)
            return "UNSUPPORTED_INPUT_KIND: 请将识别模式切换为 MinerU 文档解析，再识别 Office 文档。";
        if (mineruPageRange is not null && mineruPageRange != MineruConfig.AllPages)
        {
            return $"UNSUPPORTED_INPUT_KIND: Word/Excel/PowerPoint 文档不支持按页范围解析（当前设置 {mineruPageRange}）；请改为整篇解析。";
        }
        if (effectiveMineruTier is not MineruTier.Flash)
        {
            return "UNSUPPORTED_INPUT_KIND: Word/Excel/PowerPoint 文档需要在 Flash 档整篇解析，当前环境的 Flash 档不可用；请在设置中检查 MinerU 连接后重试。";
        }
        return null;
    }

    /// <summary>失败呈现：白名单 reason 显示可行动中文提示，未知详情不回显。</summary>
    public static string DescribeFailure(string? code, string? reason) => reason switch
    {
        "mineru_api_endpoint_incompatible" => "MinerU 连接地址不可用或不兼容（HTTP 404/405）；请在设置中检查 MinerU 连接地址。",
        "mineru_api_authentication_failed" => "MinerU 远程鉴权失败（HTTP 401/403）；请在设置中检查 MinerU 连接令牌。",
        "mineru_server_version_unsupported" => "MinerU 远程服务端版本不在受支持范围（4.1.3 及以上、低于 5）；请在设置中检查 MinerU 连接。",
        "mineru_server_contract_unsupported" => "MinerU 远程服务端未声明解析所需能力（上传与默认输出格式）；请在设置中检查 MinerU 连接。",
        "mineru_server_unreachable" => "无法连接 MinerU 远程服务或健康检查失败；请在设置中检查 MinerU 连接地址与网络。",
        "mineru_server_not_ready" => "MinerU 远程服务未就绪（模型加载中或失败）；请稍后重试。",
        _ when code is "engine_failed" or "INFERENCE_FAILED" or null or "" =>
            "识别引擎未能处理此文件，请检查文件或更换识别模式后重试。",
        _ => code,
    };

    public static string UniqueOutputPath(string directory, string sourcePath, string format, ISet<string> reserved)
    {
        string extension = format switch { "markdown" => ".md", "html" => ".html", "docx" => ".docx", "xlsx" => ".xlsx", _ => ".txt" };
        string stem = Path.GetFileNameWithoutExtension(sourcePath);
        string candidate = Path.Combine(directory, stem + extension);
        for (int suffix = 1; File.Exists(candidate) || !reserved.Add(candidate); suffix++) candidate = Path.Combine(directory, $"{stem}_{suffix}{extension}");
        return candidate;
    }
}
