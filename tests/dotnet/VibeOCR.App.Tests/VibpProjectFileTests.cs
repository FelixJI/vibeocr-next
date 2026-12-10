using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using VibeOCR.App.Web;
using VibeOCR.App.Workbench;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Xunit;

namespace VibeOCR.App.Tests;

/// <summary>#233 .vibp v1 工程格式：真实包 round-trip 与损坏/超限/引用/几何拒绝路径。
/// 图片 fixture 全部是平台可解码的真实编码字节（PNG 自带完整 zlib/CRC，
/// JPEG/BMP/EXIF 定向 JPEG 经 WIC BitmapEncoder 真实编码），不使用伪头。</summary>
public sealed class VibpProjectFileTests
{
  private const string AssetId = "0123456789abcdef0123456789abcdef";

  [Fact]
  public async Task ReadOnlyValidationChecksResourcesWithoutCreatingExtractionFiles()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] png = PngBytes(4, 3);
      string path = Path.Combine(directory, "project.vibp");
      WriteRawPackage(path, ManifestJson(png.Length), ("source.png", png));
      await VibpProjectFile.ValidateArchiveAsync(path, TestContext.Current.CancellationToken);
      Assert.Single(Directory.EnumerateFileSystemEntries(directory));
      File.Delete(path);
      WriteRawPackage(path, ManifestJson(png.Length), ("source.png", new byte[png.Length]));
      await Assert.ThrowsAsync<VibpProjectFormatException>(() => VibpProjectFile.ValidateArchiveAsync(path, TestContext.Current.CancellationToken));
      File.Delete(path);
      WriteRawPackage(path, ManifestJson(png.Length), ("source.png", png[..^1]));
      await Assert.ThrowsAsync<VibpProjectFormatException>(() => VibpProjectFile.ValidateArchiveAsync(path, TestContext.Current.CancellationToken));
      Assert.Single(Directory.EnumerateFileSystemEntries(directory));
    }
    finally { Directory.Delete(directory, recursive: true); }
  }

  [Fact]
  public async Task RoundTripSupportsRealWebpSource()
  {
    // 真实 VP8 WebP（Pillow 生成）。WebP 是可选系统 codec（微软官方
    // BitmapDecoder 不保证 inbox），
    // 测试按真实解码能力双分支：不可用时用真实 WebP 包验证安全拒绝。
    byte[] source = Convert.FromBase64String(
      "UklGRjoAAABXRUJQVlA4IC4AAACQAQCdASoEAAMAAUAmJaACdLoAA5gA/vCbQ/4DdfFtMv/ucD/uyf/2yf+pAAAA");
    Assert.Equal("RIFF"u8.ToArray(), source[..4]);
    (Guid codecId, int width, int height) probe;
    try
    {
      probe = await ProbeImageAsync(source);
    }
    catch (System.Runtime.InteropServices.COMException error)
    {
      // 已注册的 codec 也可能无法实际解码；仅平台 probe 的 COM 失败进入拒绝分支。
      TestContext.Current.TestOutputHelper!.WriteLine(
        $"Windows WebP probe failed: 0x{error.HResult:X8}: {error.Message}");
      string absentDirectory = NewTempDirectory();
      try
      {
        WriteWebpPackage(Path.Combine(absentDirectory, "project.vibp"), source);
        VibpProjectFormatException rejected = await Assert.ThrowsAsync<VibpProjectFormatException>(
          () => VibpProjectFile.ReadAsync(
            Path.Combine(absentDirectory, "project.vibp"),
            Path.Combine(absentDirectory, "open"),
            TestContext.Current.CancellationToken));
        Assert.Contains("metadata cannot be read", rejected.Message);
        Assert.IsType<System.Runtime.InteropServices.COMException>(rejected.InnerException);
        // 分层：source entry 解包后 WIC 元数据拒绝；解包目录清理由调用方
        // （owner catch）负责——本测试 finally 删除临时目录，不断言底层
        // 错误路径的目录状态。
      }
      finally
      {
        Directory.Delete(absentDirectory, recursive: true);
      }
      return;
    }
    (Guid codecId, int width, int height) = probe;
    // CodecId 由本机 decoder 实证，与模块常量一致（不凭记忆断言）。
    Assert.Equal(VibpProjectFile.WebpDecoderId, codecId);
    Assert.Equal((4, 3), (width, height));

    string directory = NewTempDirectory();
    try
    {
      var manifest = new VibpProjectManifest
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 900, Height = 600 },
        Source = new VibpSourceResource
        {
          MediaType = "image/webp",
          Width = width,
          Height = height,
          Length = source.Length,
        },
        Assets = [],
        State = new VibpEditorState { Rotation = 0, Marks = [] },
      };
      string packagePath = Path.Combine(directory, "project.vibp");
      VibpProjectFile.Write(packagePath, manifest,
        (VibpProjectEntry[])[new VibpProjectEntry("source.webp", source.Length, () => new MemoryStream(source))]);

      VibpProjectArchive archive = await VibpProjectFile.ReadAsync(
        packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken);

      Assert.Equal(source, File.ReadAllBytes(archive.SourcePath));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RoundTripsSolidToolAndContinuousIntensityBrushSize()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(64, 48);
      var manifest = new VibpProjectManifest
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 900, Height = 600 },
        Source = new VibpSourceResource
        {
          MediaType = "image/png",
          Width = 64,
          Height = 48,
          Length = source.Length,
        },
        Assets = [],
        State = new VibpEditorState
        {
          Rotation = 0,
          Marks =
          (VibpMark[])[
            new VibpMark
            {
              Id = "mark-1",
              Tool = "solid",
              Start = new VibpPoint { X = 1, Y = 2 },
              End = new VibpPoint { X = 30, Y = 20 },
              Style = new VibpMarkStyle
              {
                Color = "#010203",
                Intensity = 1.7,
                BrushSize = 42.5,
                StrokeOpacity = 65,
              },
            },
          ],
        },
      };
      string packagePath = Path.Combine(directory, "solid.vibp");
      VibpProjectFile.Write(packagePath, manifest,
        (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length, () => new MemoryStream(source))]);

      VibpProjectArchive archive = await VibpProjectFile.ReadAsync(
        packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken);

      VibpMark roundTripped = Assert.Single(archive.Manifest.State.Marks);
      VibpMarkStyle? roundTrippedStyle = roundTripped.Style;
      Assert.NotNull(roundTrippedStyle);
      Assert.Equal("solid", roundTripped.Tool);
      Assert.Equal(1.7, roundTrippedStyle.Intensity);
      Assert.Equal(42.5, roundTrippedStyle.BrushSize);
      Assert.Equal(65, roundTrippedStyle.StrokeOpacity);

      // 超界 intensity 仍拒绝。
      var invalid = manifest with
      {
        State = manifest.State with
        {
          Marks = (VibpMark[])[roundTripped with { Style = roundTrippedStyle with { Intensity = 3.5 } }],
        },
      };
      Assert.Throws<VibpProjectFormatException>(() => VibpProjectFile.Write(
        Path.Combine(directory, "bad.vibp"), invalid,
        (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length, () => new MemoryStream(source))]));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task OldMarksSerializeWithoutNewFieldsSoLegacyAppsStillAccept()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(64, 48);
      var manifest = new VibpProjectManifest
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 900, Height = 600 },
        Source = new VibpSourceResource
        {
          MediaType = "image/png",
          Width = 64,
          Height = 48,
          Length = source.Length,
        },
        Assets = [],
        State = new VibpEditorState
        {
          Rotation = 0,
          Marks =
          (VibpMark[])[
            // 仅旧工具：Regions/Zoom 均 null。
            new VibpMark
            {
              Id = "mark-1",
              Tool = "rectangle",
              Start = new VibpPoint { X = 1, Y = 2 },
              End = new VibpPoint { X = 30, Y = 20 },
            },
          ],
        },
      };
      byte[] manifestJson = JsonSerializer.SerializeToUtf8Bytes(
        manifest, VibpProjectRules.ManifestJson);
      string text = System.Text.Encoding.UTF8.GetString(manifestJson);
      // 新增可空字段为 null 时不写出：旧 app（无 Regions/Zoom DTO）读
      // 新格式不被未知字段拒绝；旧工程语义字节不变。
      Assert.DoesNotContain("\"regions\"", text, StringComparison.Ordinal);
      Assert.DoesNotContain("\"zoom\"", text, StringComparison.Ordinal);

      string packagePath = Path.Combine(directory, "legacy.vibp");
      VibpProjectFile.Write(packagePath, manifest,
        (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length, () => new MemoryStream(source))]);
      VibpProjectArchive archive = await VibpProjectFile.ReadAsync(
        packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken);
      VibpMark mark = Assert.Single(archive.Manifest.State.Marks);
      Assert.Null(mark.Regions);
      Assert.Null(mark.Zoom);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RoundTripsSpotlightRegionsAndMagnifierZoomWithFailClosedBounds()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(64, 48);
      VibpRegion[] regions =
      [
        new VibpRegion { X = 4, Y = 6, Width = 20, Height = 12 },
        new VibpRegion { X = 10, Y = 8, Width = 8, Height = 8 },
      ];
      var manifest = new VibpProjectManifest
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 900, Height = 600 },
        Source = new VibpSourceResource
        {
          MediaType = "image/png",
          Width = 64,
          Height = 48,
          Length = source.Length,
        },
        Assets = [],
        State = new VibpEditorState
        {
          Rotation = 0,
          Marks =
          (VibpMark[])[
            new VibpMark
            {
              Id = "mark-1",
              Tool = "spotlight",
              Start = new VibpPoint { X = 4, Y = 6 },
              End = new VibpPoint { X = 30, Y = 20 },
              Regions = regions,
              Style = new VibpMarkStyle
              {
                Fill = new VibpFillStyle { Color = "#000000", Opacity = 55 },
              },
            },
            new VibpMark
            {
              Id = "mark-2",
              Tool = "magnifier",
              Start = new VibpPoint { X = 8, Y = 8 },
              End = new VibpPoint { X = 48, Y = 40 },
              Zoom = 4,
            },
          ],
        },
      };
      string packagePath = Path.Combine(directory, "emphasis.vibp");
      VibpProjectFile.Write(packagePath, manifest,
        (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length, () => new MemoryStream(source))]);

      VibpProjectArchive archive = await VibpProjectFile.ReadAsync(
        packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken);

      Assert.Equal(2, archive.Manifest.State.Marks.Count);
      VibpMark spotlight = archive.Manifest.State.Marks[0]!;
      Assert.Equal("spotlight", spotlight.Tool);
      Assert.NotNull(spotlight.Regions);
      Assert.Equal(2, spotlight.Regions.Count);
      Assert.Equal(20, spotlight.Regions[0]!.Width);
      VibpMark magnifier = archive.Manifest.State.Marks[1]!;
      Assert.Equal("magnifier", magnifier.Tool);
      Assert.Equal(4, magnifier.Zoom);

      // fail closed：区域/倍率被非对应工具携带、空区域集、超界区域尺寸、
      // 倍率越界均拒绝（写与读共用 ValidateManifest）。
      VibpProjectEntry SourceEntry() =>
        new VibpProjectEntry("source.png", source.Length, () => new MemoryStream(source));
      Assert.Throws<VibpProjectFormatException>(() => VibpProjectFile.Write(
        Path.Combine(directory, "bad-tool.vibp"),
        manifest with
        {
          State = manifest.State with { Marks = (VibpMark[])[spotlight with { Tool = "rectangle" }] },
        }, (VibpProjectEntry[])[SourceEntry()]));
      Assert.Throws<VibpProjectFormatException>(() => VibpProjectFile.Write(
        Path.Combine(directory, "bad-empty.vibp"),
        manifest with
        {
          State = manifest.State with { Marks = (VibpMark[])[spotlight with { Regions = [] }] },
        }, (VibpProjectEntry[])[SourceEntry()]));
      // 零尺寸区域（Width/Height = 0）：加载后会压暗全图且无孔洞，
      // 双侧严格 > 0 拒绝；合法小正数可读。
      Assert.Throws<VibpProjectFormatException>(() => VibpProjectFile.Write(
        Path.Combine(directory, "bad-region-zero-width.vibp"),
        manifest with
        {
          State = manifest.State with
          {
            Marks = (VibpMark[])[spotlight with { Regions = (VibpRegion[])[new VibpRegion { X = 4, Y = 6, Width = 0, Height = 12 }] }],
          },
        }, (VibpProjectEntry[])[SourceEntry()]));
      Assert.Throws<VibpProjectFormatException>(() => VibpProjectFile.Write(
        Path.Combine(directory, "bad-region-zero-height.vibp"),
        manifest with
        {
          State = manifest.State with
          {
            Marks = (VibpMark[])[spotlight with { Regions = (VibpRegion[])[new VibpRegion { X = 4, Y = 6, Width = 12, Height = 0 }] }],
          },
        }, (VibpProjectEntry[])[SourceEntry()]));
      // 合法小正数区域可写可读。
      string tinyPath = Path.Combine(directory, "tiny-region.vibp");
      VibpProjectFile.Write(tinyPath,
        manifest with
        {
          State = manifest.State with
          {
            Marks = (VibpMark[])[spotlight with { Regions = (VibpRegion[])[new VibpRegion { X = 4, Y = 6, Width = 0.25, Height = 0.5 }] }],
          },
        }, (VibpProjectEntry[])[SourceEntry()]);
      VibpProjectArchive tiny = await VibpProjectFile.ReadAsync(
        tinyPath, Path.Combine(directory, "open-tiny"), TestContext.Current.CancellationToken);
      Assert.Equal(0.25, tiny.Manifest.State.Marks[0]!.Regions![0]!.Width);
      Assert.Throws<VibpProjectFormatException>(() => VibpProjectFile.Write(
        Path.Combine(directory, "bad-zoom-tool.vibp"),
        manifest with
        {
          State = manifest.State with { Marks = (VibpMark[])[magnifier with { Tool = "rectangle" }] },
        }, (VibpProjectEntry[])[SourceEntry()]));
      Assert.Throws<VibpProjectFormatException>(() => VibpProjectFile.Write(
        Path.Combine(directory, "bad-zoom-range.vibp"),
        manifest with
        {
          State = manifest.State with { Marks = (VibpMark[])[magnifier with { Zoom = 12 }] },
        }, (VibpProjectEntry[])[SourceEntry()]));
      Assert.Throws<VibpProjectFormatException>(() => VibpProjectFile.Write(
        Path.Combine(directory, "bad-region-count.vibp"),
        manifest with
        {
          State = manifest.State with
          {
            Marks =
            (VibpMark[])[
              spotlight with
              {
                Regions = Enumerable.Range(0, 17)
                  .Select(index => new VibpRegion { X = index, Y = 0, Width = 2, Height = 2 })
                  .ToList(),
              },
            ],
          },
        }, (VibpProjectEntry[])[SourceEntry()]));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task ExtractEntryAsyncObservesMidChunkCancellationDeterministically()
  {
    string directory = NewTempDirectory();
    try
    {
      // 内存生成标准 zip（NoCompression，数据 >2×CopyBuffer=64KiB，
      // 循环至少三个 chunk）；底层流在首次真实异步读取后、返回前同步
      // 取消——取消必然发生在第一个 chunk 边界，不依赖回调调度或概率。
      byte[] data = new byte[150 * 1024];
      for (int index = 0; index < data.Length; index++) data[index] = (byte)(index % 251);
      using var built = new MemoryStream();
      using (var archive = new ZipArchive(built, ZipArchiveMode.Create, leaveOpen: true))
      {
        ZipArchiveEntry entry = archive.CreateEntry("entry.bin", CompressionLevel.NoCompression);
        using (Stream writer = entry.Open())
        {
          writer.Write(data, 0, data.Length);
        }
      }
      using CancellingReadStream source = new(built.ToArray());
      using var archiveRead = new ZipArchive(source, ZipArchiveMode.Read);
      ZipArchiveEntry readEntry = archiveRead.GetEntry("entry.bin")!;
      // GetEntry 后才 arm：目录/头部读取不触发，首次 entry 数据读取才取消。
      source.Arm();
      string destinationPath = Path.Combine(directory, "entry.bin");

      await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
        VibpProjectFile.ExtractEntryAsync(
          readEntry, destinationPath, data.Length,
          VibpProjectLimits.MaximumDecompressedBytes, 0,
          source.Token));

      // 回调确实发生（非其他原因的 OCE）；目标文件未写入后续 chunk。
      Assert.True(source.Triggered);
      Assert.True(File.Exists(destinationPath));
      Assert.True(new FileInfo(destinationPath).Length < data.Length);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  /// <summary>仅在异步读取数据时取消，避免 entry.Open 的同步 ZIP 头部读取提前触发。</summary>
  private sealed class CancellingReadStream(byte[] content) : MemoryStream(content)
  {
    private readonly CancellationTokenSource cancellation = new();
    private bool armed;

    public bool Triggered { get; private set; }

    public CancellationToken Token => cancellation.Token;

    public void Arm() => armed = true;

    public override Task<int> ReadAsync(
      byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
      Task<int> read = base.ReadAsync(buffer, offset, count, cancellationToken);
      FireIfArmed();
      return read;
    }

    public override ValueTask<int> ReadAsync(
      Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
      ValueTask<int> read = base.ReadAsync(buffer, cancellationToken);
      FireIfArmed();
      return read;
    }

    protected override void Dispose(bool disposing)
    {
      if (disposing) cancellation.Dispose();
      base.Dispose(disposing);
    }

    private void FireIfArmed()
    {
      if (armed && !Triggered)
      {
        Triggered = true;
        cancellation.Cancel();
      }
    }
  }

  [Fact]
  public async Task RejectsMaliciousCentralDirectoryEntryFloodBeforeMaterialization()
  {
    string directory = NewTempDirectory();
    try
    {
      // 200 个空 entry（小文件）：EOCD 16 位 count 真实（200），但 >128，
      // 预检在 ZipArchive 物化前以格式异常拒绝。
      string packagePath = Path.Combine(directory, "flood.vibp");
      using (var built = new MemoryStream())
      {
        using (var archive = new ZipArchive(built, ZipArchiveMode.Create, leaveOpen: true))
        {
          for (int index = 0; index < 200; index++)
          {
            archive.CreateEntry($"e{index}");
          }
        }
        File.WriteAllBytes(packagePath, built.ToArray());
      }
      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"),
          TestContext.Current.CancellationToken));
      Assert.Contains("more than 128", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsForgedEocdEntryCountAndOutOfBoundsOffsets()
  {
    string directory = NewTempDirectory();
    try
    {
      // 零 entry 包：真实中央目录为空，预检拒绝。
      string packagePath = Path.Combine(directory, "empty.vibp");
      using (var built = new MemoryStream())
      {
        using (var archive = new ZipArchive(built, ZipArchiveMode.Create, leaveOpen: true))
        {
          _ = archive;
        }
        File.WriteAllBytes(packagePath, built.ToArray());
      }
      VibpProjectFormatException empty = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open1"),
          TestContext.Current.CancellationToken));
      Assert.Contains("empty", empty.Message);

      // 伪造 count：200 真实 entry 的包把 EOCD count 改写为 5，
      // 预检仍按真实扫描计数拒绝（不信任 16 位声明）。
      using (var flood = new MemoryStream())
      {
        using (var archive = new ZipArchive(flood, ZipArchiveMode.Create, leaveOpen: true))
        {
          for (int index = 0; index < 200; index++) archive.CreateEntry($"e{index}");
        }
        File.WriteAllBytes(packagePath, ForgeEocd(flood.ToArray(), entryCount: 5, directoryOffset: null));
      }
      VibpProjectFormatException forged = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open2"),
          TestContext.Current.CancellationToken));
      Assert.Contains("more than 128", forged.Message);

      // 越界中央目录偏移。
      byte[] valid = BuildSingleEntryPackage();
      File.WriteAllBytes(packagePath, ForgeEocd(valid, entryCount: 1, directoryOffset: (uint)(valid.Length + 100)));
      VibpProjectFormatException outOfBounds = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open3"),
          TestContext.Current.CancellationToken));
      Assert.Contains("out of bounds", outOfBounds.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsZip64Locator()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] valid = BuildSingleEntryPackage();
      string packagePath = Path.Combine(directory, "zip64.vibp");
      // 在 EOCD 前插入 ZIP64 locator 签名且 EOCD count 置 0xFFFF。
      int eocdIndex = FindEocd(valid);
      byte[] mutated = [.. valid];
      BinaryPrimitives.WriteUInt16LittleEndian(mutated.AsSpan(eocdIndex + 8, 2), 0xFFFF);
      BinaryPrimitives.WriteUInt32LittleEndian(mutated.AsSpan(eocdIndex - 20, 4), 0x07064b50);
      File.WriteAllBytes(packagePath, mutated);

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"),
          TestContext.Current.CancellationToken));
      Assert.Contains("ZIP64", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  private static byte[] BuildSingleEntryPackage()
  {
    using var built = new MemoryStream();
    using (var archive = new ZipArchive(built, ZipArchiveMode.Create, leaveOpen: true))
    {
      archive.CreateEntry("only");
    }
    return built.ToArray();
  }

  private static int FindEocd(byte[] package)
  {
    for (int index = package.Length - EndOfCentralDirectorySearchSpan; index >= 0; index--)
    {
      if (BinaryPrimitives.ReadUInt32LittleEndian(package.AsSpan(index, 4)) == 0x06054b50)
      {
        return index;
      }
    }
    throw new InvalidOperationException("fixture has no EOCD");
  }

  private const int EndOfCentralDirectorySearchSpan = 22;

  private static byte[] ForgeEocd(byte[] package, ushort entryCount, uint? directoryOffset)
  {
    byte[] mutated = [.. package];
    int eocdIndex = FindEocd(mutated);
    BinaryPrimitives.WriteUInt16LittleEndian(mutated.AsSpan(eocdIndex + 10, 2), entryCount);
    if (directoryOffset is { } offset)
    {
      BinaryPrimitives.WriteUInt32LittleEndian(mutated.AsSpan(eocdIndex + 16, 4), offset);
    }
    return mutated;
  }

  [Fact]
  public void CanvasTotalPixelBudgetIsEnforcedOnMetadataOnly()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(8, 6);
      VibpProjectManifest Base(int width, int height) => new()
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = width, Height = height },
        Source = new VibpSourceResource
        {
          MediaType = "image/png",
          Width = 8,
          Height = 6,
          Length = source.Length,
        },
        Assets = [],
        State = new VibpEditorState { Rotation = 0, Marks = [] },
      };
      // 边界：8000×8000 恰好 64MP 允许；小合法 source 不受影响。
      VibpProjectFile.Write(Path.Combine(directory, "edge.vibp"), Base(8000, 8000),
        (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length, () => new MemoryStream(source))]);
      // 超 1 像素即拒绝；32768² 巨大逻辑 canvas 同样拒绝（元数据层，不分配）。
      foreach ((int width, int height) in new[] { (8000, 8001), (32768, 32768) })
      {
        VibpProjectFormatException error = Assert.Throws<VibpProjectFormatException>(
          () => VibpProjectFile.Write(
            Path.Combine(directory, $"bad-{width}x{height}.vibp"), Base(width, height),
            (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length, () => new MemoryStream(source))]));
        Assert.Contains("canvas", error.Message);
      }
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public void ResizeBudgetMatchesEditorOutputLimitsOnMetadataOnly()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(8, 6);
      VibpProjectManifest Base(int width, int height) => new()
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 64, Height = 48 },
        Source = new VibpSourceResource
        {
          MediaType = "image/png",
          Width = 8,
          Height = 6,
          Length = source.Length,
        },
        Assets = [],
        State = new VibpEditorState
        {
          Rotation = 0,
          Marks = [],
          Resize = new VibpSize { Width = width, Height = height },
        },
      };
      // 边界：8000×8000 恰好 64MP 且单边 ≤16384 允许。
      VibpProjectFile.Write(Path.Combine(directory, "edge.vibp"), Base(8000, 8000),
        (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length, () => new MemoryStream(source))]);
      // 单边超 16384（旧 32768 边界内、总量未超）与总量超 64MP 均拒绝。
      foreach ((int width, int height) in new[] { (16385, 2), (16384, 4096) })
      {
        VibpProjectFormatException error = Assert.Throws<VibpProjectFormatException>(
          () => VibpProjectFile.Write(
            Path.Combine(directory, $"bad-{width}x{height}.vibp"), Base(width, height),
            (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length, () => new MemoryStream(source))]));
        Assert.Contains("resize", error.Message);
      }
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RoundTripsZeroWidthTextOutlineAndRejectsNegative()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(64, 48);
      var manifest = new VibpProjectManifest
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 900, Height = 600 },
        Source = new VibpSourceResource
        {
          MediaType = "image/png",
          Width = 64,
          Height = 48,
          Length = source.Length,
        },
        Assets = [],
        State = new VibpEditorState
        {
          Rotation = 0,
          Marks =
          (VibpMark[])[
            new VibpMark
            {
              Id = "mark-1",
              Tool = "text",
              Start = new VibpPoint { X = 1, Y = 1 },
              End = new VibpPoint { X = 80, Y = 40 },
              Text = "勾开再关",
              TextWidth = 100,
              Style = new VibpMarkStyle
              {
                TextOutline = new VibpTextOutlineStyle { Color = "#161616", Width = 0 },
              },
            },
          ],
        },
      };
      string packagePath = Path.Combine(directory, "outline.vibp");
      VibpProjectFile.Write(packagePath, manifest,
        (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length, () => new MemoryStream(source))]);

      VibpProjectArchive archive = await VibpProjectFile.ReadAsync(
        packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken);
      VibpMark roundTripped = Assert.Single(archive.Manifest.State.Marks);
      Assert.NotNull(roundTripped.Style?.TextOutline);
      Assert.Equal(0, roundTripped.Style.TextOutline.Width);
      Assert.Equal("#161616", roundTripped.Style.TextOutline.Color);

      // 负数与超上限仍拒绝。
      foreach (double badWidth in new[] { -0.5, 1001 })
      {
        var invalid = manifest with
        {
          State = manifest.State with
          {
            Marks =
            (VibpMark[])[
              roundTripped with
              {
                Style = roundTripped.Style with
                {
                  TextOutline = new VibpTextOutlineStyle { Color = "#161616", Width = badWidth },
                },
              },
            ],
          },
        };
        Assert.Throws<VibpProjectFormatException>(() => VibpProjectFile.Write(
          Path.Combine(directory, $"bad-outline-{badWidth}.vibp"), invalid,
          (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length, () => new MemoryStream(source))]));
      }
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Theory]
  [InlineData("mosaic", 0)]
  [InlineData("mosaic", 1)]
  [InlineData("mosaic", 2)]
  [InlineData("blur", 0)]
  [InlineData("blur", 1)]
  [InlineData("blur", 2)]
  public async Task RoundTripsRectangleAndBrushEffects(string tool, int pointCount)
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(64, 48);
      VibpMark mark = new()
      {
        Id = "mark-1",
        Tool = tool,
        Start = new VibpPoint { X = 1, Y = 2 },
        End = new VibpPoint { X = 30, Y = 20 },
        Points = pointCount == 0 ? null : new VibpPoint[]
          { new() { X = 1, Y = 2 }, new() { X = 30, Y = 20 } }.Take(pointCount).ToArray(),
        Style = new VibpMarkStyle { Intensity = 1.7, BrushSize = 42.5 },
      };
      var manifest = new VibpProjectManifest
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 900, Height = 600 },
        Source = new VibpSourceResource
        {
          MediaType = "image/png",
          Width = 64,
          Height = 48,
          Length = source.Length,
        },
        Assets = [],
        State = new VibpEditorState { Rotation = 0, Marks = (VibpMark[])[mark] },
      };
      string path = Path.Combine(directory, "effect.vibp");
      VibpProjectEntry[] entries =
        [new("source.png", source.Length, () => new MemoryStream(source))];
      VibpProjectFile.Write(path, manifest, entries);
      VibpProjectArchive archive = await VibpProjectFile.ReadAsync(
        path, Path.Combine(directory, "open"), TestContext.Current.CancellationToken);
      VibpMark restored = Assert.Single(archive.Manifest.State.Marks);
      Assert.Equal(tool, restored.Tool);
      Assert.Equal(mark.Style, restored.Style);
      Assert.Equal(mark.Points, restored.Points);

      if (pointCount > 0)
      {
        foreach (IReadOnlyList<VibpPoint> points in new IReadOnlyList<VibpPoint>[]
        {
          [],
          (VibpPoint[])[new() { X = double.NaN, Y = 2 }, new() { X = 3, Y = 4 }],
          Enumerable.Repeat(new VibpPoint { X = 1, Y = 2 },
            VibpProjectLimits.MaximumMarkPoints / 2 + 1).ToArray(),
        })
        {
          var invalid = manifest with
          {
            State = manifest.State with
            {
              Marks = (VibpMark[])[mark with { Points = points }, mark with { Id = "mark-2", Points = points }],
            },
          };
          Assert.Throws<VibpProjectFormatException>(() =>
            VibpProjectFile.Write(path, invalid, entries));
        }
      }
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsGlobalDecompressedBudgetAcrossEntries()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(64, 48);
      string manifestJson = ManifestJson(source.Length);
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifestJson, ("source.png", source));

      // 预算只够 manifest + 5 字节：source 流式读到中段必须触发全局计费拒绝。
      long tinyBudget = Encoding.UTF8.GetByteCount(manifestJson) + 5;
      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), tinyBudget, TestContext.Current.CancellationToken));
      Assert.Contains("decompressed", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public void WriteRejectsManifestAndEntryLengthMismatch()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      var manifest = new VibpProjectManifest
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 900, Height = 600 },
        Source = new VibpSourceResource
        {
          MediaType = "image/png",
          Width = 4,
          Height = 3,
          Length = source.Length,
        },
        Assets = [],
        State = new VibpEditorState { Rotation = 0, Marks = [] },
      };
      string packagePath = Path.Combine(directory, "project.vibp");
      // entry 声明长度与 manifest 不一致：不允许写出自读失败的包。
      VibpProjectFormatException error = Assert.Throws<VibpProjectFormatException>(() =>
        VibpProjectFile.Write(packagePath, manifest,
          (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length - 1, () => new MemoryStream(source))]));
      Assert.Contains("does not match", error.Message);
      Assert.False(File.Exists(packagePath));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public void WriteRejectsOutputExceedingFileBudgetBeforeCommit()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      var manifest = new VibpProjectManifest
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 900, Height = 600 },
        Source = new VibpSourceResource
        {
          MediaType = "image/png",
          Width = 4,
          Height = 3,
          Length = source.Length,
        },
        Assets = [],
        State = new VibpEditorState { Rotation = 0, Marks = [] },
      };
      string packagePath = Path.Combine(directory, "project.vibp");
      // 压缩后真实输出远大于 10 字节：原子提交前拒绝且不留临时文件。
      Assert.Throws<VibpProjectFormatException>(() => VibpProjectFile.Write(
        packagePath, manifest,
        (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length, () => new MemoryStream(source))],
        maximumOutputBytes: 10,
        cancellationToken: TestContext.Current.CancellationToken));
      Assert.False(File.Exists(packagePath));
      Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Theory]
  [InlineData("canvas")]
  [InlineData("source")]
  [InlineData("state")]
  public async Task RejectsExplicitNullManifestSections(string section)
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      string manifest = "{\n" +
        "  \"schemaVersion\": 1,\n" +
        $"  \"canvas\": {SectionJson(section, "canvas", "{ \"width\": 900, \"height\": 600 }")},\n" +
        $"  \"source\": {SectionJson(section, "source", $"{{ \"mediaType\": \"image/png\", \"width\": 4, \"height\": 3, \"length\": {source.Length} }}")},\n" +
        "  \"assets\": [],\n" +
        $"  \"state\": {SectionJson(section, "state", "{ \"rotation\": 0, \"marks\": [] }")}\n" +
        "}";
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifest, ("source.png", source));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("required section", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  private static string SectionJson(string section, string target, string value) =>
    section == target ? "null" : value;

  [Fact]
  public async Task RejectsExplicitNullMarkPoint()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      string manifest = ManifestJson(source.Length).Replace("\"marks\": []",
        "\"marks\": [" + MarkJson("\"tool\": \"rectangle\", \"start\": null") + "]");
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifest, ("source.png", source));

      await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsDuplicateJsonProperties()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      string manifest = ManifestJson(source.Length).Replace(
        "\"width\": 900", "\"width\": 900, \"width\": 900");
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifest, ("source.png", source));

      await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsNullAssetIdInManifest()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      byte[] asset = PngBytes(2, 2);
      // 显式 null 资产 id：不可信输入必须得到格式异常而非裸 ArgumentNullException。
      string manifest = $$"""
        {
          "schemaVersion": 1,
          "canvas": { "width": 900, "height": 600 },
          "source": { "mediaType": "image/png", "width": 4, "height": 3, "length": {{source.Length}} },
          "assets": [
            { "id": null, "width": 2, "height": 2, "length": {{asset.Length}} }
          ],
          "state": { "rotation": 0, "marks": [] }
        }
        """;
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifest,
        ("source.png", source),
        ($"asset-{AssetId}.png", asset));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("asset id", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsNullMarkIdInManifest()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      string manifest = ManifestJson(source.Length).Replace("\"marks\": []",
        "\"marks\": [" + MarkJson("\"tool\": \"rectangle\", \"start\": { \"x\": 1, \"y\": 1 }").Replace(
          "\"id\": \"mark-1\"", "\"id\": null") + "]");
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifest, ("source.png", source));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("mark id", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsNullMarkToolAsFormatException()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      string manifest = ManifestJson(source.Length).Replace("\"marks\": []",
        "\"marks\": [" + MarkJson("\"tool\": null, \"start\": { \"x\": 1, \"y\": 1 }") + "]");
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifest, ("source.png", source));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("unknown tool", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task CompositionRoundTripKeepsOriginalSourceAuthorizedAssetAndEditableState()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(6, 4), asset = PngBytes(2, 2), patch1 = PngBytes(3, 1), patch2 = PngBytes(1, 2);
      VibpProjectManifest original = FullManifest(source, asset, patch1, patch2);
      var composition = new VibpComposition(20, "image", "#ffffff", "#123456", 5, 12, "16:9", "horizontal", [], AssetId, new("vertical", 25, 50), 0);
      VibpMark originalImage = original.State.Marks.First(mark => mark.Tool == "image");
      VibpMark[] combinedMarks = [.. original.State.Marks, originalImage with { Id = "mark-102" },
        new() { Id = "mark-100", Tool = "spotlight", Start = new() { X = 1, Y = 1 }, End = new() { X = 4, Y = 3 }, Regions = (VibpRegion[])[new() { X = 1, Y = 1, Width = 3, Height = 2 }] },
        new() { Id = "mark-101", Tool = "magnifier", Start = new() { X = 0, Y = 0 }, End = new() { X = 6, Y = 4 }, Zoom = 4 }];
      VibpProjectManifest manifest = original with { State = original.State with { Composition = composition, Marks = combinedMarks } };
      string package = Path.Combine(directory, "composed.vibp");
      VibpProjectFile.Write(package, manifest,
      (VibpProjectEntry[])[new("source.png", source.Length, () => new MemoryStream(source)), new($"asset-{AssetId}.png", asset.Length, () => new MemoryStream(asset)),
       new("patch-1.png", patch1.Length, () => new MemoryStream(patch1)), new("patch-2.png", patch2.Length, () => new MemoryStream(patch2))]);
      VibpProjectArchive archive = await VibpProjectFile.ReadAsync(package, Path.Combine(directory, "opened"), TestContext.Current.CancellationToken);
      Assert.Equal(source, File.ReadAllBytes(archive.SourcePath));
      Assert.Equal(asset, File.ReadAllBytes(archive.AssetPaths[AssetId]));
      Assert.Equal(combinedMarks.Length, archive.Manifest.State.Marks.Count);
      Assert.Equal(3, archive.Manifest.State.Marks.Single(mark => mark.Id == "mark-100").Regions![0].Width);
      Assert.Equal(4, archive.Manifest.State.Marks.Single(mark => mark.Id == "mark-101").Zoom);
      Assert.Equal(composition.Cut, archive.Manifest.State.Composition!.Cut);
      Assert.Equal(AssetId, archive.Manifest.State.Composition.BackgroundAssetId);
      Assert.Empty(archive.Manifest.State.Composition.AssetIds);
      Assert.Equal(0, archive.Manifest.State.Composition.BackgroundStitchIndex);
      Assert.Equal(2, archive.Manifest.State.Marks.Count(mark => mark.Tool == "image" && mark.AssetId == AssetId));
    }
    finally { Directory.Delete(directory, recursive: true); }
  }

  [Theory]
  [InlineData(-1)]
  [InlineData(17)]
  [InlineData(0)]
  public void CompositionRejectsInvalidOrContradictoryBackgroundMembership(int index)
  {
    var composition = new VibpComposition(0, "image", "#ffffff", "#ffffff", 0, 0, "free", "horizontal",
      index == 0 ? (string[])[AssetId] : [], AssetId, BackgroundStitchIndex: index);
    VibpMark mark = new() { Id = "mark-1", Tool = "image", AssetId = AssetId, Start = new() { X = 0, Y = 0 }, End = new() { X = 1, Y = 1 } };
    Assert.Throws<VibpProjectFormatException>(() => VibpProjectRules.ValidateComposition(composition, (VibpMark[])[mark]));
  }

  [Fact]
  public async Task CompositionWithoutOptionalsOmitsNullFieldsForWebParser()
  {
    // 与前端共享真实写出物契约，防止可选字段 null 导致工程无法重开。
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(6, 4), asset = PngBytes(2, 2), patch1 = PngBytes(3, 1), patch2 = PngBytes(1, 2);
      VibpProjectManifest original = FullManifest(source, asset, patch1, patch2);
      var composition = new VibpComposition(10, "solid", "#112233", "#445566", 0, 0, "16:9", "none", []);
      VibpProjectManifest manifest = original with { State = original.State with { Composition = composition } };
      string package = Path.Combine(directory, "plain-composition.vibp");
      VibpProjectFile.Write(package, manifest,
      (VibpProjectEntry[])[new("source.png", source.Length, () => new MemoryStream(source)), new($"asset-{AssetId}.png", asset.Length, () => new MemoryStream(asset)),
       new("patch-1.png", patch1.Length, () => new MemoryStream(patch1)), new("patch-2.png", patch2.Length, () => new MemoryStream(patch2))]);
      string text;
      using (ZipArchive archive = ZipFile.OpenRead(package))
      using (var reader = new StreamReader(archive.GetEntry("manifest.json")!.Open()))
        text = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
      Assert.DoesNotContain("backgroundAssetId", text);
      Assert.DoesNotContain("backgroundStitchIndex", text);
      Assert.DoesNotContain("\"cut\"", text);
      using (JsonDocument parsed = JsonDocument.Parse(text))
      {
        JsonElement compositionElement = parsed.RootElement
          .GetProperty("state").GetProperty("composition");
        // 共享 fixture 语义相等：web 单测 import 同一文件；旧实现写出的
        // 显式 null 键会令 DeepEquals 不等，从而在这里失败。
        JsonNode fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(
          AppContext.BaseDirectory, "fixtures", "host-plain-composition.json")))!;
        Assert.True(JsonNode.DeepEquals(fixture, JsonSerializer.SerializeToNode(
          compositionElement, VibpProjectRules.ManifestJson)),
          "host-written composition must be semantically equal to the shared fixture");
      }
      VibpProjectArchive restored = await VibpProjectFile.ReadAsync(
        package, Path.Combine(directory, "open"), TestContext.Current.CancellationToken);
      Assert.Null(restored.Manifest.State.Composition!.BackgroundAssetId);
      Assert.Null(restored.Manifest.State.Composition!.Cut);
    }
    finally { Directory.Delete(directory, recursive: true); }
  }

  [Fact]
  public async Task RoundTripPreservesBytesAndManifestSemantics()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(6, 4);
      byte[] asset = PngBytes(2, 2);
      byte[] patch1 = PngBytes(3, 1);
      byte[] patch2 = PngBytes(1, 2);
      VibpProjectManifest manifest = FullManifest(source, asset, patch1, patch2);
      string packagePath = Path.Combine(directory, "project.vibp");

      VibpProjectFile.Write(packagePath, manifest,
      (VibpProjectEntry[])[
        new VibpProjectEntry("source.png", source.Length, () => new MemoryStream(source)),
        new VibpProjectEntry($"asset-{AssetId}.png", asset.Length, () => new MemoryStream(asset)),
        new VibpProjectEntry("patch-1.png", patch1.Length, () => new MemoryStream(patch1)),
        new VibpProjectEntry("patch-2.png", patch2.Length, () => new MemoryStream(patch2)),
      ]);

      string extractDirectory = Path.Combine(directory, "open");
      VibpProjectArchive archive = await VibpProjectFile.ReadAsync(
        packagePath, extractDirectory, TestContext.Current.CancellationToken);

      string expected = JsonSerializer.Serialize(manifest, VibpProjectRules.ManifestJson);
      string actual = JsonSerializer.Serialize(archive.Manifest, VibpProjectRules.ManifestJson);
      Assert.Equal(expected, actual);

      Assert.Equal(source, File.ReadAllBytes(archive.SourcePath));
      Assert.Equal(asset, File.ReadAllBytes(archive.AssetPaths[AssetId]));
      Assert.Equal(patch1, File.ReadAllBytes(archive.PatchPaths[1]));
      Assert.Equal(patch2, File.ReadAllBytes(archive.PatchPaths[2]));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Theory]
  [InlineData("image/jpeg")]
  [InlineData("image/bmp")]
  public async Task RoundTripSupportsNonPngSources(string mediaType)
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = await EncodeImageAsync(mediaType, 4, 3);
      string entryName = mediaType switch
      {
        "image/jpeg" => "source.jpg",
        _ => "source.bmp",
      };
      var manifest = new VibpProjectManifest
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 900, Height = 600 },
        Source = new VibpSourceResource
        {
          MediaType = mediaType,
          Width = 4,
          Height = 3,
          Length = source.Length,
        },
        Assets = [],
        State = new VibpEditorState { Rotation = 0, Marks = [] },
      };
      string packagePath = Path.Combine(directory, "project.vibp");
      VibpProjectFile.Write(packagePath, manifest,
        (VibpProjectEntry[])[new VibpProjectEntry(entryName, source.Length, () => new MemoryStream(source))]);

      VibpProjectArchive archive = await VibpProjectFile.ReadAsync(
        packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken);

      Assert.Equal(4, archive.Manifest.Source.Width);
      Assert.Equal(source, File.ReadAllBytes(archive.SourcePath));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  /// <summary>EXIF 定向 JPEG：manifest 声明浏览器 natural（定向后）尺寸；
  /// 校验必须沿 OrientedPixelWidth/Height 语义，未定向 PixelWidth 会错判为不匹配。</summary>
  [Fact]
  public async Task RoundTripSupportsExifOrientedJpegSource()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = await EncodeOrientedJpegAsync(4, 3, orientation: 6);
      (int orientedWidth, int orientedHeight, int pixelWidth, int pixelHeight) =
        await ProbeJpegDimensionsAsync(source);
      // fixture 事实自证：EXIF orientation=6 已写入，定向后宽高互换。
      Assert.Equal(4, pixelWidth);
      Assert.Equal(3, pixelHeight);
      Assert.Equal(3, orientedWidth);
      Assert.Equal(4, orientedHeight);

      var manifest = new VibpProjectManifest
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 900, Height = 600 },
        Source = new VibpSourceResource
        {
          MediaType = "image/jpeg",
          Width = orientedWidth,
          Height = orientedHeight,
          Length = source.Length,
        },
        Assets = [],
        State = new VibpEditorState { Rotation = 0, Marks = [] },
      };
      string packagePath = Path.Combine(directory, "project.vibp");
      VibpProjectFile.Write(packagePath, manifest,
        (VibpProjectEntry[])[new VibpProjectEntry("source.jpg", source.Length, () => new MemoryStream(source))]);

      VibpProjectArchive archive = await VibpProjectFile.ReadAsync(
        packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken);

      Assert.Equal(orientedWidth, archive.Manifest.Source.Width);
      Assert.Equal(orientedHeight, archive.Manifest.Source.Height);
      Assert.Equal(source, File.ReadAllBytes(archive.SourcePath));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsSourceContainerMismatch()
  {
    string directory = NewTempDirectory();
    try
    {
      // manifest 声明 PNG，entry 实际是平台真实编码的 JPEG。
      byte[] jpeg = await EncodeImageAsync("image/jpeg", 4, 3);
      var manifest = new VibpProjectManifest
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 900, Height = 600 },
        Source = new VibpSourceResource
        {
          MediaType = "image/png",
          Width = 4,
          Height = 3,
          Length = jpeg.Length,
        },
        Assets = [],
        State = new VibpEditorState { Rotation = 0, Marks = [] },
      };
      string packagePath = Path.Combine(directory, "project.vibp");
      VibpProjectFile.Write(packagePath, manifest,
        (VibpProjectEntry[])[new VibpProjectEntry("source.png", jpeg.Length, () => new MemoryStream(jpeg))]);

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("different container", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsUnknownSchemaVersion()
  {
    string directory = NewTempDirectory();
    try
    {
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath,
        """
        {
          "schemaVersion": 2,
          "canvas": { "width": 900, "height": 600 },
          "source": { "mediaType": "image/png", "width": 4, "height": 3, "length": 999 },
          "assets": [],
          "state": { "rotation": 0, "marks": [] }
        }
        """);

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("schemaVersion", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsMissingManifestEntry()
  {
    string directory = NewTempDirectory();
    try
    {
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, (string?)null, ("source.png", PngBytes(4, 3)));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("manifest.json", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsDuplicateEntryNames()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, ManifestJson(source.Length),
        ("source.png", source),
        ("source.png", source));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("duplicated", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsUndeclaredAndMissingEntries()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      string packageWithExtra = Path.Combine(directory, "extra.vibp");
      WriteRawPackage(packageWithExtra, ManifestJson(source.Length),
        ("source.png", source),
        ("extra.bin", [1]));
      VibpProjectFormatException extra = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packageWithExtra, Path.Combine(directory, "open1"), TestContext.Current.CancellationToken));
      Assert.Contains("undeclared", extra.Message);

      string packageMissingSource = Path.Combine(directory, "missing.vibp");
      WriteRawPackage(packageMissingSource, ManifestJson(source.Length),
        ("extra-alias.png", source));
      await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packageMissingSource, Path.Combine(directory, "open2"), TestContext.Current.CancellationToken));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsDeclaredLengthMismatchWithActualBytes()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, ManifestJson(declaredSourceLength: 3),
        ("source.png", source));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("declared", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsEntryCountOverLimit()
  {
    string directory = NewTempDirectory();
    try
    {
      string packagePath = Path.Combine(directory, "project.vibp");
      using (var file = new FileStream(packagePath, FileMode.CreateNew))
      using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
      {
        for (int index = 0; index <= VibpProjectLimits.MaximumEntries; index++)
        {
          ZipArchiveEntry entry = archive.CreateEntry($"e{index}.bin");
          using Stream stream = entry.Open();
          stream.WriteByte(1);
        }
      }

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("entries", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsNestedOrDirectoryEntryNames()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, ManifestJson(source.Length),
        ("source.png", source),
        ("nested/source.png", source));

      await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));

      string directoryEntryPath = Path.Combine(directory, "dir-entry.vibp");
      WriteRawPackage(directoryEntryPath, ManifestJson(source.Length),
        ("source.png", source),
        ("source.png/", []));

      await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          directoryEntryPath, Path.Combine(directory, "open2"), TestContext.Current.CancellationToken));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsOversizeManifestEntry()
  {
    string directory = NewTempDirectory();
    try
    {
      string packagePath = Path.Combine(directory, "project.vibp");
      byte[] manifest = new byte[(int)VibpProjectLimits.MaximumManifestBytes + 1];
      WriteRawPackage(packagePath, manifest, ("source.png", PngBytes(4, 3)));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("budget", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsUnknownManifestFieldAndMissingRequiredField()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      string extra = Path.Combine(directory, "extra.vibp");
      WriteRawPackage(extra, ManifestJson(source.Length).Replace(
        "\"canvas\"", "\"oops\": 1,\n  \"canvas\""), ("source.png", source));
      await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          extra, Path.Combine(directory, "open1"), TestContext.Current.CancellationToken));

      string missing = Path.Combine(directory, "missing.vibp");
      WriteRawPackage(missing, """
        {
          "schemaVersion": 1,
          "source": { "mediaType": "image/png", "width": 4, "height": 3, "length": 10 }
        }
        """, ("source.png", source));
      await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          missing, Path.Combine(directory, "open2"), TestContext.Current.CancellationToken));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsPatchRectOutsideSourceBounds()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      string manifest = ManifestJson(source.Length).Replace(
        "\"marks\": []",
        "\"marks\": [], \"patches\": [{ \"id\": 1, \"x\": 2, \"y\": 0, \"width\": 3, \"height\": 1, \"length\": 10 }]");
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifest,
        ("source.png", source),
        ("patch-1.png", PngBytes(3, 1)));

      await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsPatchPngDimensionMismatchWithRect()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      byte[] patch = PngBytes(2, 2);
      string manifest = ManifestJson(source.Length).Replace(
        "\"marks\": []",
        "\"marks\": [], \"patches\": [{ \"id\": 1, \"x\": 0, \"y\": 0, \"width\": 2, \"height\": 1, \"length\": " +
        patch.Length + " }]");
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifest,
        ("source.png", source),
        ("patch-1.png", patch));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("patch 1", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsPatchPerPixelBudget()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(1024, 1024);
      byte[] patch = PngBytes(2, 2);
      string manifest = ManifestJson(source.Length).Replace(
        "\"mediaType\": \"image/png\", \"width\": 4, \"height\": 3",
        "\"mediaType\": \"image/png\", \"width\": 1024, \"height\": 1024").Replace(
        "\"marks\": []",
        "\"marks\": [], \"patches\": [{ \"id\": 1, \"x\": 0, \"y\": 0, \"width\": 1001, \"height\": 1000, \"length\": " +
        patch.Length + " }]");
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifest,
        ("source.png", source),
        ("patch-1.png", patch));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("pixel budget", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsUnknownAssetReference()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      byte[] asset = PngBytes(2, 2);
      string manifest = ManifestJson(source.Length, assetId: AssetId).Replace(
        "\"assetId\": \"" + AssetId + "\"",
        "\"assetId\": \"ffffffffffffffffffffffffffffffff\"");
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifest,
        ("source.png", source),
        ($"asset-{AssetId}.png", asset));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("unknown asset", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsUnreferencedAsset()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      byte[] asset = PngBytes(2, 2);
      // 声明资产并补齐 entry，但 marks 为空：没有任何 image mark 引用。
      string manifest = $$"""
        {
          "schemaVersion": 1,
          "canvas": { "width": 900, "height": 600 },
          "source": { "mediaType": "image/png", "width": 4, "height": 3, "length": {{source.Length}} },
          "assets": [
            { "id": "{{AssetId}}", "width": 2, "height": 2, "length": {{asset.Length}} }
          ],
          "state": { "rotation": 0, "marks": [] }
        }
        """;
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifest,
        ("source.png", source),
        ($"asset-{AssetId}.png", asset));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("not referenced", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsDuplicateMarkIds()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      string manifest = ManifestJson(source.Length).Replace("\"marks\": []",
        "\"marks\": [" + MarkJson("\"tool\": \"rectangle\", \"start\": { \"x\": 1, \"y\": 1 }, \"groupId\": \"group-1\"") + "," +
        MarkJson("\"tool\": \"rectangle\", \"start\": { \"x\": 1, \"y\": 1 }, \"groupId\": \"group-2\"") + "]");
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifest, ("source.png", source));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("duplicated", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsUnknownMarkTool()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      string manifest = ManifestJson(source.Length).Replace("\"marks\": []",
        "\"marks\": [" + MarkJson("\"tool\": \"spray\", \"start\": { \"x\": 1, \"y\": 1 }") + "]");
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifest, ("source.png", source));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("unknown tool", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsOutOfRangeMarkCoordinate()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      string manifest = ManifestJson(source.Length).Replace("\"marks\": []",
        "\"marks\": [" + MarkJson("\"tool\": \"rectangle\", \"start\": { \"x\": 100000000, \"y\": 0 }") + "]");
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifest, ("source.png", source));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("coordinate", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task RejectsMarkRotationNotMultipleOf90()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      string manifest = ManifestJson(source.Length).Replace("\"marks\": []",
        "\"marks\": [" + MarkJson("\"tool\": \"rectangle\", \"start\": { \"x\": 1, \"y\": 1 }, \"rotation\": 45") + "]");
      string packagePath = Path.Combine(directory, "project.vibp");
      WriteRawPackage(packagePath, manifest, ("source.png", source));

      VibpProjectFormatException error = await Assert.ThrowsAsync<VibpProjectFormatException>(
        () => VibpProjectFile.ReadAsync(
          packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken));
      Assert.Contains("multiple of 90", error.Message);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public void WriteRejectsEntryProducingMoreBytesThanDeclared()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      var manifest = new VibpProjectManifest
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 900, Height = 600 },
        Source = new VibpSourceResource
        {
          MediaType = "image/png",
          Width = 4,
          Height = 3,
          Length = source.Length - 1,
        },
        Assets = [],
        State = new VibpEditorState { Rotation = 0, Marks = [] },
      };
      string packagePath = Path.Combine(directory, "project.vibp");
      Assert.Throws<VibpProjectFormatException>(() => VibpProjectFile.Write(
        packagePath, manifest,
        (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length - 1, () => new MemoryStream(source))]));
      Assert.False(File.Exists(packagePath));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public void WriteFailurePreservesExistingPackageAndCleansTemporaryFiles()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(4, 3);
      var manifest = new VibpProjectManifest
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 900, Height = 600 },
        Source = new VibpSourceResource
        {
          MediaType = "image/png",
          Width = 4,
          Height = 3,
          Length = source.Length,
        },
        Assets = [],
        State = new VibpEditorState { Rotation = 0, Marks = [] },
      };
      string packagePath = Path.Combine(directory, "project.vibp");
      VibpProjectFile.Write(packagePath, manifest,
        (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length, () => new MemoryStream(source))]);
      byte[] original = File.ReadAllBytes(packagePath);

      Assert.Throws<IOException>(() => VibpProjectFile.Write(packagePath, manifest,
        (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length, () => new ExplodingStream(source))]));

      Assert.Equal(original, File.ReadAllBytes(packagePath));
      Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  private static string NewTempDirectory() =>
    Directory.CreateDirectory(Path.Combine(
      Path.GetTempPath(), $"vibp-{Guid.NewGuid():N}")).FullName;

  private static VibpProjectManifest FullManifest(
    byte[] source, byte[] asset, byte[] patch1, byte[] patch2) => new()
    {
      SchemaVersion = 1,
      Canvas = new VibpCanvas { Width = 900, Height = 600 },
      Source = new VibpSourceResource
      {
        MediaType = "image/png",
        Width = 6,
        Height = 4,
        Length = source.Length,
      },
      Assets =
    (VibpAssetResource[])[
      new VibpAssetResource
      {
        Id = AssetId, Width = 2, Height = 2, Length = asset.Length,
      },
    ],
      State = new VibpEditorState
      {
        Rotation = 90,
        Crop = new VibpCrop
        {
          Start = new VibpPoint { X = 10, Y = 12 },
          End = new VibpPoint { X = 400.5, Y = 300.25 },
        },
        Resize = new VibpSize { Width = 320, Height = 200 },
        Marks =
      (VibpMark[])[
        new VibpMark
        {
          Id = "mark-1", Tool = "image",
          Start = new VibpPoint { X = 100, Y = 120 },
          End = new VibpPoint { X = 180, Y = 200 },
          AssetId = AssetId,
          GroupId = "group-1",
          Locked = true,
          Rotation = 90,
          FlipX = true,
          ObjectScale = 1.5,
        },
        new VibpMark
        {
          Id = "mark-2", Tool = "pen",
          Start = new VibpPoint { X = 1, Y = 1 },
          End = new VibpPoint { X = 9, Y = 9 },
          Points =
          (VibpPoint[])[
            new VibpPoint { X = 1, Y = 1 },
            new VibpPoint { X = 4, Y = 5 },
            new VibpPoint { X = 9, Y = 9 },
          ],
          Style = new VibpMarkStyle
          {
            Color = "#f38b35",
            StrokeWidth = 5,
            StrokeOpacity = 80,
          },
        },
        new VibpMark
        {
          Id = "mark-3", Tool = "text",
          Start = new VibpPoint { X = 20, Y = 20 },
          End = new VibpPoint { X = 120, Y = 60 },
          Text = "标题文字",
          TextWidth = 100.5,
          Style = new VibpMarkStyle
          {
            FontFamily = "Segoe UI",
            FontBold = true,
            FontItalic = false,
            FontUnderline = true,
            TextAlign = "center",
            FontSize = 32,
            TextOutline = new VibpTextOutlineStyle { Color = "#ffffff", Width = 2 },
            TextBackground = new VibpFillStyle { Color = "#1f6feb", Opacity = 40 },
          },
        },
        new VibpMark
        {
          Id = "mark-4", Tool = "numbering",
          Start = new VibpPoint { X = 50, Y = 50 },
          End = new VibpPoint { X = 70, Y = 70 },
          Ordinal = 3,
          Style = new VibpMarkStyle
          {
            NumberFormat = "upper",
            NumberShape = "circle",
          },
        },
        new VibpMark
        {
          Id = "mark-5", Tool = "rectangle",
          Start = new VibpPoint { X = 200, Y = 200 },
          End = new VibpPoint { X = 300, Y = 260 },
          Style = new VibpMarkStyle
          {
            Color = "#e02020",
            LineStyle = "dashed",
            CornerRadius = 6,
            Fill = new VibpFillStyle { Color = "#12a150", Opacity = 50, Enabled = true },
          },
        },
        new VibpMark
        {
          Id = "mark-6", Tool = "callout",
          Start = new VibpPoint { X = 220, Y = 220 },
          End = new VibpPoint { X = 260, Y = 240 },
          Text = "说明",
          Style = new VibpMarkStyle { CalloutStyle = "arrow", ArrowStyle = "hollow", ArrowDouble = true },
        },
      ],
        Patches =
      (VibpPatch[])[
        new VibpPatch { Id = 1, X = 0, Y = 0, Width = 3, Height = 1, Length = patch1.Length },
        new VibpPatch { Id = 2, X = 4, Y = 1, Width = 1, Height = 2, Length = patch2.Length },
      ],
      },
    };

  /// <summary>构造合法基础 manifest JSON（供负路径直接改写）。</summary>
  private static string ManifestJson(long? declaredSourceLength = null, string? assetId = null)
  {
    byte[] source = PngBytes(4, 3);
    long length = declaredSourceLength ?? source.Length;
    string assets = assetId is null
      ? "[]"
      : $$"""
        [
          { "id": "{{assetId}}", "width": 2, "height": 2, "length": {{PngBytes(2, 2).Length}} }
        ]
        """;
    string marks = assetId is null
      ? "[]"
      : $$"""
        [
          {
            "id": "mark-1",
            "tool": "image",
            "start": { "x": 1, "y": 1 },
            "end": { "x": 2, "y": 2 },
            "assetId": "{{assetId}}"
          }
        ]
        """;
    return $$"""
      {
        "schemaVersion": 1,
        "canvas": { "width": 900, "height": 600 },
        "source": { "mediaType": "image/png", "width": 4, "height": 3, "length": {{length}} },
        "assets": {{assets}},
        "state": { "rotation": 0, "marks": {{marks}} }
      }
      """;
  }

  private static string MarkJson(string replacement) => $$"""
    {
      "id": "mark-1",
      "end": { "x": 3, "y": 2 },
      {{replacement}}
    }
    """;

  private static void WriteRawPackage(
    string path, string? manifestJson, params (string Name, byte[] Data)[] entries)
  {
    using var file = new FileStream(path, FileMode.CreateNew);
    using var archive = new ZipArchive(file, ZipArchiveMode.Create);
    if (manifestJson is not null)
    {
      ZipArchiveEntry manifestEntry = archive.CreateEntry("manifest.json");
      using (Stream stream = manifestEntry.Open())
      {
        stream.Write(Encoding.UTF8.GetBytes(manifestJson));
      }
    }
    foreach ((string name, byte[] data) in entries)
    {
      ZipArchiveEntry entry = archive.CreateEntry(name);
      using Stream stream = entry.Open();
      stream.Write(data);
    }
  }

  private static void WriteRawPackage(
    string path, byte[] manifest, params (string Name, byte[] Data)[] entries)
  {
    using var file = new FileStream(path, FileMode.CreateNew);
    using var archive = new ZipArchive(file, ZipArchiveMode.Create);
    ZipArchiveEntry manifestEntry = archive.CreateEntry("manifest.json");
    using (Stream stream = manifestEntry.Open())
    {
      stream.Write(manifest);
    }
    foreach ((string name, byte[] data) in entries)
    {
      ZipArchiveEntry entry = archive.CreateEntry(name);
      using Stream stream = entry.Open();
      stream.Write(data);
    }
  }

  private sealed class ExplodingStream(byte[] payload) : Stream
  {
    private int written;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => payload.Length;
    public override long Position { get; set; }

    public override int Read(byte[] buffer, int offset, int count)
    {
      if (written >= payload.Length / 2)
      {
        throw new IOException("simulated device failure");
      }
      int chunk = Math.Min(count, payload.Length / 2 - written);
      Array.Copy(payload, written, buffer, offset, chunk);
      written += chunk;
      return chunk;
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
  }

  // ---- 真实编码字节构造：PNG 自带完整 zlib/CRC；JPEG/BMP/EXIF 定向 JPEG 走 WIC 平台编码。----

  /// <summary>经 WIC BitmapEncoder 真实编码的 JPEG/BMP 字节（平台可解码）。</summary>
  private static async Task<byte[]> EncodeImageAsync(string mediaType, int width, int height)
  {
    Guid encoderId = mediaType switch
    {
      "image/jpeg" => BitmapEncoder.JpegEncoderId,
      _ => BitmapEncoder.BmpEncoderId,
    };
    using var memory = new InMemoryRandomAccessStream();
    BitmapEncoder encoder = await BitmapEncoder.CreateAsync(encoderId, memory);
    encoder.SetPixelData(
      BitmapPixelFormat.Rgba8, BitmapAlphaMode.Straight,
      (uint)width, (uint)height, 96, 96, new byte[width * height * 4]);
    await encoder.FlushAsync();
    return await ReadAllBytesAsync(memory);
  }

  /// <summary>带 System.Photo.Orientation 的真实 JPEG（orientation 6 = 90° 顺时针）。</summary>
  private static async Task<byte[]> EncodeOrientedJpegAsync(int width, int height, ushort orientation)
  {
    using var memory = new InMemoryRandomAccessStream();
    BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, memory);
    encoder.SetPixelData(
      BitmapPixelFormat.Rgba8, BitmapAlphaMode.Straight,
      (uint)width, (uint)height, 96, 96, new byte[width * height * 4]);
    BitmapPropertySet properties = new()
    {
      ["System.Photo.Orientation"] = new BitmapTypedValue(orientation, PropertyType.UInt16),
    };
    await encoder.BitmapProperties.SetPropertiesAsync(properties);
    await encoder.FlushAsync();
    return await ReadAllBytesAsync(memory);
  }

  /// <summary>fixture 自证：EXIF 确实写入且 WIC 定向语义生效（未定向/定向宽高互换）。</summary>
  private static async Task<(int OrientedWidth, int OrientedHeight, int PixelWidth, int PixelHeight)>
    ProbeJpegDimensionsAsync(byte[] jpeg)
  {
    using var memory = await WriteToStreamAsync(jpeg);
    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(memory);
    return ((int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight,
      (int)decoder.PixelWidth, (int)decoder.PixelHeight);
  }

  /// <summary>本机平台 decoder 实证：CodecId + 定向后尺寸。</summary>
  private static async Task<(Guid CodecId, int Width, int Height)> ProbeImageAsync(byte[] image)
  {
    using var memory = await WriteToStreamAsync(image);
    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(memory);
    return (decoder.DecoderInformation.CodecId,
      (int)decoder.OrientedPixelWidth, (int)decoder.OrientedPixelHeight);
  }

  /// <summary>写入声明 image/webp 的真实 WebP 工程（供安全拒绝分支）。</summary>
  private static void WriteWebpPackage(string packagePath, byte[] source)
  {
    var manifest = new VibpProjectManifest
    {
      SchemaVersion = 1,
      Canvas = new VibpCanvas { Width = 4, Height = 3 },
      Source = new VibpSourceResource
      {
        MediaType = "image/webp",
        Width = 4,
        Height = 3,
        Length = source.Length,
      },
      Assets = [],
      State = new VibpEditorState { Rotation = 0, Marks = [] },
    };
    VibpProjectFile.Write(packagePath, manifest,
      (VibpProjectEntry[])[new VibpProjectEntry("source.webp", source.Length, () => new MemoryStream(source))]);
  }

  private static async Task<InMemoryRandomAccessStream> WriteToStreamAsync(byte[] image)
  {
    var memory = new InMemoryRandomAccessStream();
    using (var writer = new DataWriter(memory))
    {
      writer.WriteBytes(image);
      await writer.StoreAsync();
      writer.DetachStream();
    }
    memory.Seek(0);
    return memory;
  }

  private static async Task<byte[]> ReadAllBytesAsync(InMemoryRandomAccessStream memory)
  {
    using var reader = new DataReader(memory.GetInputStreamAt(0));
    await reader.LoadAsync((uint)memory.Size);
    byte[] bytes = new byte[memory.Size];
    reader.ReadBytes(bytes);
    return bytes;
  }

  private static readonly uint[] Crc32Table = BuildCrc32Table();

  private static uint[] BuildCrc32Table()
  {
    uint[] table = new uint[256];
    for (uint index = 0; index < 256; index++)
    {
      uint value = index;
      for (int bit = 0; bit < 8; bit++)
      {
        value = (value & 1) != 0 ? 0xedb88320u ^ (value >> 1) : value >> 1;
      }
      table[index] = value;
    }
    return table;
  }

  /// <summary>CRC32 大端 4 字节（供其他测试 fixture 复用同一算法）。</summary>
  internal static byte[] CrcChunkBytes(byte[] payload)
  {
    uint crc = Crc32(payload);
    return [(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc];
  }

  private static uint Crc32(byte[] data)
  {
    uint crc = 0xffffffffu;
    foreach (byte value in data)
    {
      crc = Crc32Table[(crc ^ value) & 0xff] ^ (crc >> 8);
    }
    return crc ^ 0xffffffffu;
  }

  private static byte[] Adler32(byte[] data)
  {
    uint a = 1, b = 0;
    foreach (byte value in data)
    {
      a = (a + value) % 65521u;
      b = (b + a) % 65521u;
    }
    uint checksum = b << 16 | a;
    return [(byte)(checksum >> 24), (byte)(checksum >> 16), (byte)(checksum >> 8), (byte)checksum];
  }

  [Fact]
  public async Task WriteAsyncReadsOpenedResourcesAfterSessionRelease()
  {
    string directory = NewTempDirectory();
    try
    {
      using var broker = new WorkbenchResourceBroker(directory);
      var resources = new WorkbenchResourcesOwner(broker, directory, new WorkbenchOperations());
      byte[] source = PngBytes(6, 4);
      byte[] asset = PngBytes(2, 2);
      byte[] patch1 = PngBytes(3, 1);
      byte[] patch2 = PngBytes(1, 2);
      var sourceResource = await resources.PublishFileAsync(
        source, "image/png", ".png", TestContext.Current.CancellationToken);
      var assetResource = await resources.PublishFileAsync(
        asset, "image/png", ".png", TestContext.Current.CancellationToken);
      using FileStream sourceStream = new(sourceResource.Path, FileMode.Open, FileAccess.Read,
        FileShare.Read | FileShare.Delete);
      using FileStream assetStream = new(assetResource.Path, FileMode.Open, FileAccess.Read,
        FileShare.Read | FileShare.Delete);
      long sourceLength = sourceStream.Length;
      long assetLength = assetStream.Length;
      resources.ReleaseResource(sourceResource.Reference);
      resources.ReleaseResource(assetResource.Reference);
      Assert.False(File.Exists(sourceResource.Path));
      Assert.False(File.Exists(assetResource.Path));

      string packagePath = Path.Combine(directory, "held.vibp");
      await VibpProjectFile.WriteAsync(packagePath, FullManifest(source, asset, patch1, patch2),
      (VibpProjectEntry[])[
        new("source.png", sourceLength, () => sourceStream),
        new($"asset-{AssetId}.png", assetLength, () => assetStream),
        new("patch-1.png", patch1.Length, () => new MemoryStream(patch1)),
        new("patch-2.png", patch2.Length, () => new MemoryStream(patch2)),
      ], TestContext.Current.CancellationToken);

      VibpProjectArchive archive = await VibpProjectFile.ReadAsync(
        packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken);
      Assert.Equal(source, await File.ReadAllBytesAsync(
        archive.SourcePath, TestContext.Current.CancellationToken));
      Assert.Equal(asset, await File.ReadAllBytesAsync(
        archive.AssetPaths[AssetId], TestContext.Current.CancellationToken));
      Assert.False(sourceStream.CanRead);
      Assert.False(assetStream.CanRead);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }
  [Fact]
  public async Task WriteAsyncCancelsMidCopyKeepsOldTargetAndCleansTemporary()
  {
    string directory = NewTempDirectory();
    try
    {
      // 旧目标文件先存在：取消必须保留其字节且不残留 .tmp。
      string packagePath = Path.Combine(directory, "cancel.vibp");
      byte[] original = [0x11, 0x22, 0x33];
      File.WriteAllBytes(packagePath, original);
      byte[] source = PngBytes(64, 48);
      var manifest = new VibpProjectManifest
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 64, Height = 48 },
        Source = new VibpSourceResource
        {
          MediaType = "image/png",
          Width = 64,
          Height = 48,
          Length = source.Length,
        },
        Assets = [],
        State = new VibpEditorState { Rotation = 0, Marks = [] },
      };
      using var cancellation = new CancellationTokenSource();
      // 可控门控流：首次读取后同步取消（确定性，不依赖定时/调度）。
      using GatedEntryStream gated = new(source, cancellation);
      var entry = new VibpProjectEntry("source.png", source.Length, () => gated);

      await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
        VibpProjectFile.WriteAsync(packagePath, manifest, (VibpProjectEntry[])[entry], cancellation.Token));

      Assert.True(gated.Triggered);
      Assert.Equal(original, await File.ReadAllBytesAsync(
        packagePath, TestContext.Current.CancellationToken));
      Assert.Empty(Directory.GetFiles(directory, "*.tmp", SearchOption.TopDirectoryOnly));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task WriteAsyncRunsOffCallingThreadAndRoundTrips()
  {
    string directory = NewTempDirectory();
    try
    {
      byte[] source = PngBytes(64, 48);
      var manifest = new VibpProjectManifest
      {
        SchemaVersion = 1,
        Canvas = new VibpCanvas { Width = 64, Height = 48 },
        Source = new VibpSourceResource
        {
          MediaType = "image/png",
          Width = 64,
          Height = 48,
          Length = source.Length,
        },
        Assets = [],
        State = new VibpEditorState { Rotation = 0, Marks = [] },
      };
      string packagePath = Path.Combine(directory, "roundtrip.vibp");
      System.Threading.Tasks.Task writeTask;
      lock (GateSync.Root)
      {
        // 持门期间启动写入：调用线程不被阻塞（后台执行），释放后完成。
        writeTask = VibpProjectFile.WriteAsync(
          packagePath, manifest,
          (VibpProjectEntry[])[new VibpProjectEntry("source.png", source.Length,
            () => new BlockingGateStream(source))],
          TestContext.Current.CancellationToken);
        Assert.False(writeTask.IsCompleted);
      }
      await writeTask.WaitAsync(
        TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

      VibpProjectArchive archive = await VibpProjectFile.ReadAsync(
        packagePath, Path.Combine(directory, "open"), TestContext.Current.CancellationToken);
      Assert.Equal(source, await File.ReadAllBytesAsync(
        archive.SourcePath, TestContext.Current.CancellationToken));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  /// <summary>同步门：构造后持有，使后台写入在读取 source 时阻塞。</summary>
  private static class GateSync
  {
    public static readonly object Root = new();
  }

  private sealed class BlockingGateStream(byte[] content) : MemoryStream(content)
  {
    public override int Read(byte[] buffer, int offset, int count)
    {
      // 后台线程进入读取后必须能拿到门：门只在主线程持有时阻塞。
      lock (GateSync.Root)
      {
        return base.Read(buffer, offset, count);
      }
    }
  }

  /// <summary>首次读取后同步取消的门控流（确定性取消 seam）。</summary>
  private sealed class GatedEntryStream(
    byte[] content, CancellationTokenSource cancellation) : MemoryStream(content)
  {
    public bool Triggered { get; private set; }

    public override int Read(byte[] buffer, int offset, int count)
    {
      int read = base.Read(buffer, offset, count);
      if (read > 0 && !Triggered)
      {
        Triggered = true;
        cancellation.Cancel();
      }
      return read;
    }
  }

  private static byte[] PngChunk(string type, byte[] data)
  {
    byte[] payload = [.. Encoding.ASCII.GetBytes(type), .. data];
    byte[] chunk = new byte[12 + data.Length];
    BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(0, 4), (uint)data.Length);
    payload.CopyTo(chunk, 4);
    BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length, 4), Crc32(payload));
    return chunk;
  }

  /// <summary>真实 PNG（8bit RGB，完整 zlib/Adler32/CRC32，平台可解码）。</summary>
  private static byte[] PngBytes(int width, int height)
  {
    return BuildPngCore(width, height);
  }

  /// <summary>供同仓其他接线测试复用的真实 PNG 构造。</summary>
  internal static byte[] BuildPng(int width, int height) => BuildPngCore(width, height);

  private static byte[] BuildPngCore(int width, int height)
  {
    byte[] scanlines = new byte[height * (1 + width * 3)];
    for (int index = 0; index < scanlines.Length; index++)
    {
      scanlines[index] = (byte)(index % 251);
    }
    using var deflated = new MemoryStream();
    using (var deflater = new DeflateStream(deflated, CompressionLevel.Fastest, leaveOpen: true))
    {
      deflater.Write(scanlines);
    }
    byte[] zlib = [0x78, 0x01, .. deflated.ToArray(), .. Adler32(scanlines)];
    byte[] header = new byte[13];
    BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), width);
    BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4, 4), height);
    header[8] = 8;   // bit depth
    header[9] = 2;   // truecolor
    header[10] = 0;  // compression
    header[11] = 0;  // filter
    header[12] = 0;  // interlace
    return
    [
      0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a,
      .. PngChunk("IHDR", header),
      .. PngChunk("IDAT", zlib),
      .. PngChunk("IEND", []),
    ];
  }
}
