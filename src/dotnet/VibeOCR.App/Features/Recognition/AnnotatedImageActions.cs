using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace VibeOCR.App.Features.Recognition;

public interface IAnnotatedImagePlatform
{
  Task CopyImageAsync(string sourcePath, CancellationToken cancellationToken);

  Task<bool> SaveImageAsync(string sourcePath, CancellationToken cancellationToken, nint? pickerOwner = null);

  /// <summary>只选保存目标并返回路径（不创建占位文件）；用户取消返回 null。</summary>
  Task<string?> PickSaveImagePathAsync(CancellationToken cancellationToken, nint? pickerOwner = null);

  Task CopyTextAsync(string text, CancellationToken cancellationToken);
}

public sealed class AnnotatedImagePlatform(Func<nint> windowHandle) : IAnnotatedImagePlatform
{
  private static long snapshotSequence;

  internal static string NextSnapshotFileName() => string.Create(CultureInfo.InvariantCulture,
    $"snapshot-{DateTime.Now:yyyyMMdd-HHmmssfff}-{Interlocked.Increment(ref snapshotSequence):D4}");

  public async Task CopyImageAsync(
    string sourcePath,
    CancellationToken cancellationToken)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
    // CreateFromFile 绑定路径后剪贴板延迟 OpenReadAsync 会在 >260 字符路径上抛 FileNotFoundException，故改走内存引用。
    using IRandomAccessStream image = await OpenClipboardImageAsync(sourcePath, cancellationToken);
    var package = new DataPackage
    {
      RequestedOperation = DataPackageOperation.Copy,
    };
    package.SetBitmap(RandomAccessStreamReference.CreateFromStream(image));
    for (int attempt = 0; ; attempt++)
    {
      cancellationToken.ThrowIfCancellationRequested();
      try
      {
        Clipboard.SetContent(package);
        Clipboard.Flush();
        return;
      }
      catch (COMException) when (attempt < 4)
      {
        await Task.Delay(TimeSpan.FromMilliseconds(40 * (attempt + 1)), cancellationToken);
      }
      catch (COMException error)
      {
        throw new ClipboardBusyException(error);
      }
    }
  }

  internal static async Task<IRandomAccessStream> OpenClipboardImageAsync(
    string sourcePath,
    CancellationToken cancellationToken)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
    cancellationToken.ThrowIfCancellationRequested();
    InMemoryRandomAccessStream buffered = new();
    try
    {
      await using FileStream source = File.OpenRead(sourcePath);
      using IRandomAccessStream random = source.AsRandomAccessStream();
      await RandomAccessStream.CopyAsync(random, buffered).AsTask(cancellationToken);
      buffered.Seek(0);
      return buffered;
    }
    catch
    {
      buffered.Dispose();
      throw;
    }
  }

  public async Task CopyTextAsync(
    string text,
    CancellationToken cancellationToken)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(text);
    var package = new DataPackage
    {
      RequestedOperation = DataPackageOperation.Copy,
    };
    package.SetText(text);
    for (int attempt = 0; ; attempt++)
    {
      cancellationToken.ThrowIfCancellationRequested();
      try
      {
        Clipboard.SetContent(package);
        Clipboard.Flush();
        return;
      }
      catch (COMException) when (attempt < 4)
      {
        await Task.Delay(TimeSpan.FromMilliseconds(40 * (attempt + 1)), cancellationToken);
      }
      catch (COMException error)
      {
        throw new ClipboardBusyException(error);
      }
    }
  }

  /// <summary>
  /// 先选目标、后编码的保存入口：选择器弹出前不做任何 PNG 编码或临时资源上传，
  /// 取消时零编码/零上传。App SDK 选择器只返回路径且不创建占位文件，由调用方在
  /// 用户选定目标后用 <see cref="WriteImageBytesAsync"/> 原子写入。
  /// </summary>
  public Task<string?> PickSaveImagePathAsync(CancellationToken cancellationToken, nint? pickerOwner = null) =>
    PickImagePathAsync(false, pickerOwner, cancellationToken);

  private async Task<string?> PickImagePathAsync(bool jpeg, nint? pickerOwner, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    nint owner = pickerOwner ?? windowHandle();
    if (owner == nint.Zero) throw new InvalidOperationException("无法获取截图保存窗口。");
    FileSavePicker picker = new(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(owner))
    {
      SuggestedStartLocation = PickerLocationId.PicturesLibrary,
      SuggestedFileName = NextSnapshotFileName(),
    };
    string extension = jpeg ? ".jpg" : ".png";
    picker.FileTypeChoices.Add(jpeg ? "JPEG 图片" : "PNG 图片", [extension]);
    string? path = (await picker.PickSaveFileAsync().AsTask(cancellationToken))?.Path;
    cancellationToken.ThrowIfCancellationRequested();
    if (path is not null && !string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("保存文件扩展名必须与当前图片格式一致。");
    return path;
  }

  public async Task<bool> SaveImageAsync(
    string sourcePath,
    CancellationToken cancellationToken,
    nint? pickerOwner = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
    bool jpeg = string.Equals(Path.GetExtension(sourcePath), ".jpg", StringComparison.OrdinalIgnoreCase);
    string? destinationPath = await PickImagePathAsync(jpeg, pickerOwner, cancellationToken);
    if (destinationPath is null) return false;
    await WriteImageCopyAsync(sourcePath, destinationPath, cancellationToken);
    return true;
  }

  internal static async Task WriteImageCopyAsync(
    string sourcePath, string destinationPath, CancellationToken cancellationToken)
  {
    await using FileStream source = File.Open(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    await WriteImageStreamAsync(source, destinationPath, cancellationToken);
  }

  internal static async Task WriteImageBytesAsync(
    byte[] image, string destinationPath, CancellationToken cancellationToken)
  {
    if (image is not { Length: > 0 }) throw new ArgumentException("The image is empty.", nameof(image));
    using var source = new MemoryStream(image, writable: false);
    await WriteImageStreamAsync(source, destinationPath, cancellationToken);
  }

  private static async Task WriteImageStreamAsync(
    Stream source, string destinationPath, CancellationToken cancellationToken)
  {
    string temporaryPath = Path.Combine(Path.GetDirectoryName(destinationPath)!,
      $".vibeocr-{Guid.NewGuid():N}.tmp");
    try
    {
      await using (FileStream destination = new(temporaryPath, FileMode.CreateNew, FileAccess.Write,
        FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
      {
        await source.CopyToAsync(destination, cancellationToken);
        await destination.FlushAsync(cancellationToken);
      }
      cancellationToken.ThrowIfCancellationRequested();
      File.Move(temporaryPath, destinationPath, overwrite: true);
    }
    finally
    {
      try { File.Delete(temporaryPath); }
      catch (IOException) { }
      catch (UnauthorizedAccessException) { }
    }
  }
}
