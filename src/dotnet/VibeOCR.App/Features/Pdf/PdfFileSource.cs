using Microsoft.UI;
using Microsoft.Windows.Storage.Pickers;

namespace VibeOCR.App.Features.Pdf;

/// <summary>
/// 桌面 PDF 文件选择器：与 <c>ResultActions</c> 的导出一致，走 Windows App SDK
/// 路径选择器（进程内公共文件对话框，直接 owner 为主窗口），不经独立 broker 进程
/// 承载的 WinRT 选择器；只返回路径，不产生 StorageFile 访问授权开销。
/// </summary>
public sealed class PdfFileSource(Func<nint> windowHandle) : IPdfFileSource
{
    public async Task<string?> PickFileAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        nint owner = windowHandle();
        if (owner == nint.Zero) throw new InvalidOperationException("无法获取 PDF 文件选择窗口。");
        FileOpenPicker picker = new(Win32Interop.GetWindowIdFromWindow(owner))
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            // 列表视图：不枚举/解码目录缩略图，大目录或云盘重定向目录下打开更快。
            ViewMode = PickerViewMode.List,
        };
        picker.FileTypeFilter.Add(".pdf");
        string? path = (await picker.PickSingleFileAsync().AsTask(cancellationToken))?.Path;
        cancellationToken.ThrowIfCancellationRequested();
        return path;
    }
}
