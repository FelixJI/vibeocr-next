using System.Text;
using VibeOCR.App.Services;
using Xunit;

namespace VibeOCR.App.Tests;

public sealed class AtomicFileTests
{
  [Fact]
  public void NewExportDoesNotReplaceAFileCreatedBeforeCommit()
  {
    string directory = Directory.CreateTempSubdirectory("atomic-").FullName;
    string target = Path.Combine(directory, "note.txt");
    try
    {
      Assert.Throws<IOException>(() => AtomicFile.Write(target, stream =>
      {
        stream.Write("new note"u8);
        File.WriteAllText(target, "created by another save");
      }, TestContext.Current.CancellationToken, overwrite: false));
      Assert.Equal("created by another save", File.ReadAllText(target));
      Assert.Equal([target], Directory.GetFiles(directory));
    }
    finally
    {
      File.Delete(target);
      Directory.Delete(directory);
    }
  }

  [Fact]
  public void CancellationAfterWriteBeforeCommitPreservesTargetAndCleansTemporaryFile()
  {
    string directory = Path.Combine(Path.GetTempPath(), $"atomic-{Guid.NewGuid():N}");
    Directory.CreateDirectory(directory);
    string path = Path.Combine(directory, "settings.json");
    File.WriteAllText(path, "original");
    using var cancellation = new CancellationTokenSource();
    bool writeCompleted = false;
    try
    {
      Assert.ThrowsAny<OperationCanceledException>(() => AtomicFile.Write(path, stream =>
      {
        stream.Write(Encoding.UTF8.GetBytes("replacement"));
        cancellation.Cancel();
        writeCompleted = true;
      }, cancellation.Token));

      Assert.True(writeCompleted);
      Assert.Equal("original", File.ReadAllText(path));
      Assert.Empty(Directory.EnumerateFiles(directory, ".settings.json.*.tmp"));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public void FailedWritePreservesExistingTargetAndCleansTemporaryFile()
  {
    string directory = Path.Combine(Path.GetTempPath(), $"atomic-{Guid.NewGuid():N}");
    string path = Path.Combine(directory, "settings.json");
    Directory.CreateDirectory(directory);
    File.WriteAllText(path, "original");
    try
    {
      Assert.Throws<IOException>(() => AtomicFile.Write(path, stream =>
      {
        stream.Write(Encoding.UTF8.GetBytes("partial"));
        throw new IOException("write failed");
      }, TestContext.Current.CancellationToken));

      Assert.Equal("original", File.ReadAllText(path));
      Assert.Empty(Directory.EnumerateFiles(directory, ".settings.json.*.tmp"));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }
}
