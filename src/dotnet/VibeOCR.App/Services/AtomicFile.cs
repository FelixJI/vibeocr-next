using System.Text;

namespace VibeOCR.App.Services;

internal static class AtomicFile
{
  public static void Write(
    string path, Action<Stream> write, CancellationToken cancellationToken = default, bool overwrite = true)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(path);
    ArgumentNullException.ThrowIfNull(write);
    cancellationToken.ThrowIfCancellationRequested();

    string target = Path.GetFullPath(path);
    string directory = Path.GetDirectoryName(target) ?? Directory.GetCurrentDirectory();
    Directory.CreateDirectory(directory);
    string temporary = Path.Combine(
      directory,
      $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.tmp");
    try
    {
      using (var stream = new FileStream(
        temporary,
        FileMode.CreateNew,
        FileAccess.Write,
        FileShare.None))
      {
        write(stream);
        stream.Flush(flushToDisk: true);
      }
      // 原子提交前观察取消：此时临时文件完整但尚未替换目标。
      cancellationToken.ThrowIfCancellationRequested();
      File.Move(temporary, target, overwrite);
    }
    catch
    {
      try
      {
        File.Delete(temporary);
      }
      catch (IOException)
      {
        // Preserve the original write/replace failure.
      }
      catch (UnauthorizedAccessException)
      {
        // Preserve the original write/replace failure.
      }
      throw;
    }
  }

  public static void WriteAllText(string path, string content)
  {
    Write(path, stream =>
    {
      using var writer = new StreamWriter(
        stream,
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        leaveOpen: true);
      writer.Write(content);
      writer.Flush();
    });
  }
}
