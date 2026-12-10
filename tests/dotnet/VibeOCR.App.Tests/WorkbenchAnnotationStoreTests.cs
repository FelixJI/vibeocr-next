using System.Buffers.Binary;
using System.Text;
using VibeOCR.App.Web;
using VibeOCR.App.Features.Recognition;
using Xunit;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace VibeOCR.App.Tests;

public sealed class WorkbenchAnnotationStoreTests : IDisposable
{
  private static readonly byte[] Png = Convert.FromBase64String(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
  private readonly string resourceRoot = Path.Combine(
    Path.GetTempPath(),
    $"vibeocr-annotation-store-{Guid.NewGuid():N}");

  public WorkbenchAnnotationStoreTests()
  {
    Directory.CreateDirectory(resourceRoot);
  }

  [Fact]
  public async Task LongAndShortAnnotationPathsProduceDecodableClipboardBitmapReferences()
  {
    // 对照：同一条 CreateFromFile→GetBitmapAsync→OpenReadAsync 链在短路径可用，缺陷只在 >260 字符路径触发。
    string shortPath = Path.Combine(resourceRoot, "short.png");
    await File.WriteAllBytesAsync(shortPath, Png, TestContext.Current.CancellationToken);
    Windows.Storage.StorageFile shortFile = await Windows.Storage.StorageFile.GetFileFromPathAsync(shortPath);
    var filePackage = new Windows.ApplicationModel.DataTransfer.DataPackage();
    filePackage.SetBitmap(RandomAccessStreamReference.CreateFromFile(shortFile));
    RandomAccessStreamReference fileBitmap = await filePackage.GetView().GetBitmapAsync();
    using (IRandomAccessStreamWithContentType fileRead = await fileBitmap.OpenReadAsync())
    {
      Assert.Equal(1u, (await BitmapDecoder.CreateAsync(fileRead)).PixelWidth);
    }

    string directory = Path.Combine(resourceRoot, new string('a', 100), new string('b', 100));
    Directory.CreateDirectory(directory);
    string longPath = Path.Combine(directory, "annotation.png");
    Assert.True(longPath.Length > 260);
    await File.WriteAllBytesAsync(longPath, Png, TestContext.Current.CancellationToken);
    Assert.Equal(Png, await File.ReadAllBytesAsync(longPath, TestContext.Current.CancellationToken));
    foreach (string path in new[] { shortPath, longPath })
    {
      using IRandomAccessStream image = await AnnotatedImagePlatform.OpenClipboardImageAsync(
        path, TestContext.Current.CancellationToken);
      Assert.Equal((ulong)Png.Length, image.Size);
      var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
      package.SetBitmap(RandomAccessStreamReference.CreateFromStream(image));
      RandomAccessStreamReference bitmap = await package.GetView().GetBitmapAsync();
      using IRandomAccessStreamWithContentType read = await bitmap.OpenReadAsync();
      BitmapDecoder decoder = await BitmapDecoder.CreateAsync(read);
      Assert.Equal(1u, decoder.PixelWidth);
      Assert.Equal(1u, decoder.PixelHeight);
      Assert.Equal(4, (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8,
        BitmapAlphaMode.Ignore, new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation,
        ColorManagementMode.DoNotColorManage)).DetachPixelData().Length);
    }
  }

  [Fact]
  public async Task OpenClipboardImageFailsFastWhenAlreadyCancelled()
  {
    string source = Path.Combine(resourceRoot, "cancelled.png");
    await File.WriteAllBytesAsync(source, Png, TestContext.Current.CancellationToken);
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
      AnnotatedImagePlatform.OpenClipboardImageAsync(source, cancelled.Token));
  }

  [Fact]
  public void SnapshotNamesContainTimestampAndIncreasingSequence()
  {
    string first = AnnotatedImagePlatform.NextSnapshotFileName();
    string second = AnnotatedImagePlatform.NextSnapshotFileName();
    Assert.Matches(@"^snapshot-\d{8}-\d{9}-\d{4,}$", first);
    Assert.Matches(@"^snapshot-\d{8}-\d{9}-\d{4,}$", second);
    Assert.True(long.Parse(second.Split('-')[3], System.Globalization.CultureInfo.InvariantCulture) >
      long.Parse(first.Split('-')[3], System.Globalization.CultureInfo.InvariantCulture));
  }

  [Fact]
  public async Task SaveWritesTheExactSnapshotAndCancellationKeepsExistingImage()
  {
    string source = Path.Combine(resourceRoot, "source.png");
    string destination = Path.Combine(resourceRoot, "existing.png");
    byte[] original = [4, 5, 6];
    await File.WriteAllBytesAsync(source, Png, TestContext.Current.CancellationToken);
    await File.WriteAllBytesAsync(destination, original, TestContext.Current.CancellationToken);
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
      AnnotatedImagePlatform.WriteImageCopyAsync(source, destination, cancelled.Token));
    Assert.Equal(original, await File.ReadAllBytesAsync(destination, TestContext.Current.CancellationToken));
    Assert.Equal(Png, await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken));
    Assert.Empty(Directory.GetFiles(resourceRoot, "*.tmp"));
    await AnnotatedImagePlatform.WriteImageCopyAsync(source, destination,
      TestContext.Current.CancellationToken);
    Assert.Equal(Png, await File.ReadAllBytesAsync(destination, TestContext.Current.CancellationToken));
    Assert.Equal(Png, await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken));
  }

  [Fact]
  public async Task JpegUploadDecodesPixelsAndRetainsItsRealFormatAndDimensions()
  {
    using var encoded = new InMemoryRandomAccessStream();
    BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, encoded);
    encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
      2, 1, 96, 96, [0, 0, 255, 255, 0, 255, 0, 255]);
    await encoder.FlushAsync();
    encoded.Seek(0);
    using var upload = encoded.AsStreamForRead();
    using var store = new WorkbenchAnnotationStore(resourceRoot);
    WorkbenchAnnotationLease lease = await store.UploadImageAsync(upload, "image/jpeg",
      TestContext.Current.CancellationToken);
    using WorkbenchAnnotationFile image = store.Take(lease.ResourceUri);
    Assert.Equal("image/jpeg", image.MediaType);
    Assert.EndsWith(".jpg", image.Path, StringComparison.Ordinal);
    Assert.Equal(2, image.Width);
    Assert.Equal(1, image.Height);
    await using FileStream file = File.OpenRead(image.Path);
    using var random = file.AsRandomAccessStream();
    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(random);
    Assert.Equal(BitmapDecoder.JpegDecoderId, decoder.DecoderInformation.CodecId);
    Assert.Equal(8, (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8,
      BitmapAlphaMode.Ignore, new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation,
      ColorManagementMode.DoNotColorManage)).DetachPixelData().Length);
    await Assert.ThrowsAsync<WorkbenchAnnotationAccessException>(() =>
      store.UploadImageAsync(new MemoryStream(Png), "image/jpeg",
        TestContext.Current.CancellationToken));
    await Assert.ThrowsAsync<WorkbenchAnnotationAccessException>(() =>
      store.UploadImageAsync(new MemoryStream([0xff, 0xd8, 0xff, 0xe0, 0, 16]),
        "image/jpeg", TestContext.Current.CancellationToken));
  }

  [Fact]
  public async Task UploadReturnsOpaqueSameOriginUriAndTakeIsOneShot()
  {
    using WorkbenchAnnotationStore store = new(resourceRoot);
    await using MemoryStream upload = new(Png);

    WorkbenchAnnotationLease lease = await store.UploadPngAsync(
      upload,
      TestContext.Current.CancellationToken);

    Assert.StartsWith(
      "https://app.vibeocr/__annotation/",
      lease.ResourceUri.AbsoluteUri,
      StringComparison.Ordinal);
    Assert.DoesNotContain(resourceRoot, lease.ResourceUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
    string path;
    using (WorkbenchAnnotationFile annotation = store.Take(lease.ResourceUri))
    {
      path = annotation.Path;
      Assert.Equal(Png, await File.ReadAllBytesAsync(
        path,
        TestContext.Current.CancellationToken));
      Assert.Throws<WorkbenchAnnotationAccessException>(() => store.Take(lease.ResourceUri));
    }
    Assert.False(File.Exists(path));
  }

  [Fact]
  public async Task UploadParsesPngChunksAndRejectsMalformedOrOversizedImages()
  {
    using WorkbenchAnnotationStore store = new(resourceRoot);
    byte[][] invalidImages =
    [
      [.. Png.AsSpan(0, 8), 1, 2, 3, 4],
      BuildPng(1, 1, includeHeader: false),
      Png[..^12],
      BuildPng(1, 1, duplicateHeader: true),
      BuildPng(1, 1, invalidHeaderLength: true),
      BuildPng(0, 1),
      BuildPng(32_769, 1),
      BuildPng(20_000, 20_000),
    ];

    foreach (byte[] invalidImage in invalidImages)
    {
      await using MemoryStream upload = new(invalidImage);
      await Assert.ThrowsAsync<WorkbenchAnnotationAccessException>(() =>
        store.UploadPngAsync(upload, TestContext.Current.CancellationToken));
    }

    await using MemoryStream validUpload = new(Png);
    WorkbenchAnnotationLease valid = await store.UploadPngAsync(
      validUpload,
      TestContext.Current.CancellationToken);
    using WorkbenchAnnotationFile annotation = store.Take(valid.ResourceUri);
    Assert.Equal(Png, await File.ReadAllBytesAsync(
      annotation.Path,
      TestContext.Current.CancellationToken));
  }

  [Fact]
  public async Task UploadRejectsNonPngAndOversizedContentWithoutLeavingFiles()
  {
    using WorkbenchAnnotationStore store = new(
      resourceRoot,
      maximumPngBytes: Png.Length);
    await using MemoryStream invalid = new(Encoding.UTF8.GetBytes("not a png"));
    await Assert.ThrowsAsync<WorkbenchAnnotationAccessException>(() =>
      store.UploadPngAsync(invalid, TestContext.Current.CancellationToken));
    await using MemoryStream oversized = new([.. Png, 4]);
    await Assert.ThrowsAsync<WorkbenchAnnotationAccessException>(() =>
      store.UploadPngAsync(oversized, TestContext.Current.CancellationToken));

    Assert.Empty(Directory.EnumerateFiles(resourceRoot, "*", SearchOption.AllDirectories));
  }

  [Fact]
  public async Task LargeScreenshotUploadReadsTheRequestStreamInFewRoundTrips()
  {
    // WebView2 请求体每次 ReadAsync 都是一次跨进程往返且续体回 UI 线程：4 MiB 截图
    // 按 64 KiB 分块需要 65 次读取才能开始校验、再发保存命令；大块读取必须把这个
    // 次数压到个位数，否则“点击保存到对话框弹出”会随图片体积线性变慢。
    byte[] large = BuildPng(2048, 512, imageDataBytes: 4 * 1024 * 1024);
    await using CountingPngStream upload = new(large);
    using WorkbenchAnnotationStore store = new(resourceRoot);

    WorkbenchAnnotationLease lease = await store.UploadPngAsync(
      upload,
      TestContext.Current.CancellationToken);

    Assert.InRange(upload.Reads, 1, 8);
    using WorkbenchAnnotationFile image = store.Take(lease.ResourceUri);
    Assert.Equal(2048, image.Width);
    Assert.Equal(512, image.Height);
    Assert.Equal(large, await File.ReadAllBytesAsync(image.Path, TestContext.Current.CancellationToken));
  }

  [Fact]
  public async Task ExpiredLeaseIsRejectedAndDeleted()
  {
    AdjustableTimeProvider clock = new(
      new DateTimeOffset(2026, 8, 30, 12, 0, 0, TimeSpan.Zero));
    using WorkbenchAnnotationStore store = new(resourceRoot, clock);
    await using MemoryStream upload = new(Png);
    WorkbenchAnnotationLease lease = await store.UploadPngAsync(
      upload,
      TestContext.Current.CancellationToken);
    clock.Advance(WorkbenchAnnotationStore.DefaultLifetime + TimeSpan.FromSeconds(1));

    Assert.Throws<WorkbenchAnnotationAccessException>(() => store.Take(lease.ResourceUri));
    Assert.Empty(Directory.EnumerateFiles(resourceRoot, "*", SearchOption.AllDirectories));
  }

  [Fact]
  public async Task UploadSweepsExpiredLeaseBeforeApplyingEntryQuota()
  {
    AdjustableTimeProvider clock = new(
      new DateTimeOffset(2026, 8, 30, 12, 0, 0, TimeSpan.Zero));
    using WorkbenchAnnotationStore store = new(
      resourceRoot,
      clock,
      maximumUnconsumedEntries: 1);
    await using MemoryStream firstUpload = new(Png);
    WorkbenchAnnotationLease first = await store.UploadPngAsync(
      firstUpload,
      TestContext.Current.CancellationToken);
    clock.Advance(WorkbenchAnnotationStore.DefaultLifetime + TimeSpan.FromSeconds(1));

    await using MemoryStream secondUpload = new(Png);
    WorkbenchAnnotationLease second = await store.UploadPngAsync(
      secondUpload,
      TestContext.Current.CancellationToken);

    Assert.Throws<WorkbenchAnnotationAccessException>(() => store.Take(first.ResourceUri));
    using WorkbenchAnnotationFile current = store.Take(second.ResourceUri);
    Assert.Single(Directory.EnumerateFiles(resourceRoot, "*", SearchOption.AllDirectories));
  }

  [Fact]
  public async Task UploadEnforcesEntryAndAggregateCompressedByteQuotas()
  {
    using (WorkbenchAnnotationStore entryLimited = new(
      resourceRoot,
      maximumUnconsumedEntries: 1))
    {
      WorkbenchAnnotationLease first = await UploadAsync(entryLimited, Png);
      await Assert.ThrowsAsync<WorkbenchAnnotationAccessException>(() =>
        UploadAsync(entryLimited, Png));
      using WorkbenchAnnotationFile consumed = entryLimited.Take(first.ResourceUri);
      WorkbenchAnnotationLease afterConsume = await UploadAsync(entryLimited, Png);
      using WorkbenchAnnotationFile consumedAgain = entryLimited.Take(
        afterConsume.ResourceUri);
    }

    using WorkbenchAnnotationStore bytesLimited = new(
      resourceRoot,
      maximumPngBytes: Png.Length,
      maximumUnconsumedEntries: 2,
      maximumSessionPngBytes: Png.Length);
    WorkbenchAnnotationLease withinQuota = await UploadAsync(bytesLimited, Png);
    await Assert.ThrowsAsync<WorkbenchAnnotationAccessException>(() =>
      UploadAsync(bytesLimited, Png));
    using WorkbenchAnnotationFile released = bytesLimited.Take(withinQuota.ResourceUri);
    WorkbenchAnnotationLease afterRelease = await UploadAsync(bytesLimited, Png);
    using WorkbenchAnnotationFile final = bytesLimited.Take(afterRelease.ResourceUri);
  }

  [Fact]
  public async Task ConcurrentUploadCannotStageBytesBeyondSessionQuota()
  {
    using WorkbenchAnnotationStore store = new(
      resourceRoot,
      maximumPngBytes: Png.Length,
      maximumUnconsumedEntries: 2,
      maximumSessionPngBytes: Png.Length);
    await using BlockingPngStream blocked = new(Png);
    Task<WorkbenchAnnotationLease> firstUpload = store.UploadPngAsync(
      blocked,
      TestContext.Current.CancellationToken);
    await blocked.WaitUntilBlockedAsync();

    await Assert.ThrowsAsync<WorkbenchAnnotationAccessException>(() =>
      UploadAsync(store, Png));
    FileInfo[] staged = [.. Directory
      .EnumerateFiles(resourceRoot, "*", SearchOption.AllDirectories)
      .Select(path => new FileInfo(path))];
    Assert.Single(staged);
    Assert.True(staged.Sum(file => file.Length) <= Png.Length);

    blocked.Complete();
    WorkbenchAnnotationLease lease = await firstUpload;
    using WorkbenchAnnotationFile consumed = store.Take(lease.ResourceUri);
  }

  [Fact]
  public async Task CancelledUploadReleasesStagedByteReservation()
  {
    using WorkbenchAnnotationStore store = new(
      resourceRoot,
      maximumPngBytes: Png.Length,
      maximumSessionPngBytes: Png.Length);
    await using BlockingPngStream blocked = new(Png);
    using CancellationTokenSource cancellation = new();
    Task<WorkbenchAnnotationLease> cancelledUpload = store.UploadPngAsync(
      blocked,
      cancellation.Token);
    await blocked.WaitUntilBlockedAsync();

    cancellation.Cancel();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledUpload);
    WorkbenchAnnotationLease retry = await UploadAsync(store, Png);
    using WorkbenchAnnotationFile consumed = store.Take(retry.ResourceUri);
  }

  [Fact]
  public async Task DisposeReleasesReservationAndActiveUploadCleansTemporaryFile()
  {
    WorkbenchAnnotationStore store = new(
      resourceRoot,
      maximumPngBytes: Png.Length,
      maximumSessionPngBytes: Png.Length);
    await using BlockingPngStream blocked = new(Png);
    Task<WorkbenchAnnotationLease> upload = store.UploadPngAsync(
      blocked,
      TestContext.Current.CancellationToken);
    await blocked.WaitUntilBlockedAsync();

    Assert.Equal(1, store.ActiveCounts.Reservations);
    store.Dispose();
    blocked.Complete();
    await Assert.ThrowsAsync<ObjectDisposedException>(() => upload);
    Assert.Equal((0, 0, 0), store.ActiveCounts);
    Assert.Empty(Directory.EnumerateFiles(resourceRoot, "*", SearchOption.AllDirectories));
  }

  [Theory]
  [InlineData("http://app.vibeocr/__annotation/00000000000000000000000000000000")]
  [InlineData("https://other.vibeocr/__annotation/00000000000000000000000000000000")]
  [InlineData("https://app.vibeocr/__annotation/00000000000000000000000000000000?x=1")]
  [InlineData("https://app.vibeocr/__annotation/../00000000000000000000000000000000")]
  public void ResourceUriRejectsAnythingOutsideExactOpaqueRoute(string value) =>
    Assert.False(WorkbenchAnnotationStore.IsResourceUri(new Uri(value)));

  private static async Task<WorkbenchAnnotationLease> UploadAsync(
    WorkbenchAnnotationStore store,
    byte[] content)
  {
    await using MemoryStream upload = new(content);
    return await store.UploadPngAsync(upload, TestContext.Current.CancellationToken);
  }

  private static byte[] BuildPng(
    uint width,
    uint height,
    bool includeHeader = true,
    bool duplicateHeader = false,
    bool invalidHeaderLength = false,
    int imageDataBytes = 0)
  {
    using MemoryStream png = new();
    png.Write(Png.AsSpan(0, 8));
    byte[] header = new byte[invalidHeaderLength ? 12 : 13];
    if (header.Length == 13)
    {
      BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), width);
      BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), height);
      header[8] = 8;
      header[9] = 6;
    }
    if (includeHeader)
    {
      WriteChunk(png, "IHDR", header);
    }
    if (duplicateHeader)
    {
      WriteChunk(png, "IHDR", header);
    }
    WriteChunk(png, "IDAT", new byte[imageDataBytes]);
    WriteChunk(png, "IEND", []);
    return png.ToArray();
  }

  private static void WriteChunk(Stream destination, string type, byte[] data)
  {
    Span<byte> length = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32BigEndian(length, checked((uint)data.Length));
    destination.Write(length);
    destination.Write(Encoding.ASCII.GetBytes(type));
    destination.Write(data);
    // 标准 PNG CRC32（预置/异或 0xFFFFFFFF），与生产校验一致。
    uint crc = 0xFFFF_FFFFu;
    crc = UpdateCrc(crc, Encoding.ASCII.GetBytes(type));
    crc = UpdateCrc(crc, data);
    Span<byte> crcBytes = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc ^ 0xFFFF_FFFFu);
    destination.Write(crcBytes);
  }

  private static uint UpdateCrc(uint crc, byte[] data)
  {
    uint current = crc;
    foreach (byte value in data)
    {
      current = CrcTable[(current ^ value) & 0xFF] ^ (current >> 8);
    }
    return current;
  }

  private static readonly uint[] CrcTable = BuildCrcTable();

  private static uint[] BuildCrcTable()
  {
    uint[] table = new uint[256];
    for (uint index = 0; index < 256; index++)
    {
      uint value = index;
      for (int bit = 0; bit < 8; bit++)
      {
        value = (value & 1) != 0 ? 0xEDB8_8320u ^ (value >> 1) : value >> 1;
      }
      table[index] = value;
    }
    return table;
  }

  public void Dispose()
  {
    Directory.Delete(resourceRoot, recursive: true);
  }

  private sealed class AdjustableTimeProvider(DateTimeOffset utcNow) : TimeProvider
  {
    public override DateTimeOffset GetUtcNow() => utcNow;

    public void Advance(TimeSpan duration) => utcNow += duration;
  }

  private sealed class CountingPngStream(byte[] content) : Stream
  {
    private long position;
    private int readCount;

    public int Reads => Volatile.Read(ref readCount);

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => content.Length;

    public override long Position
    {
      get => throw new NotSupportedException();
      set => throw new NotSupportedException();
    }

    // 模拟按请求大小返回可用字节的请求体：读取次数由调用方缓冲区大小决定。
    public override ValueTask<int> ReadAsync(
      Memory<byte> buffer,
      CancellationToken cancellationToken = default)
    {
      cancellationToken.ThrowIfCancellationRequested();
      Interlocked.Increment(ref readCount);
      int read = (int)Math.Min(buffer.Length, content.Length - position);
      content.AsSpan((int)position, read).CopyTo(buffer.Span);
      position += read;
      return ValueTask.FromResult(read);
    }

    public override int Read(byte[] buffer, int offset, int count) =>
      throw new NotSupportedException();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) =>
      throw new NotSupportedException();

    public override void SetLength(long value) =>
      throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
      throw new NotSupportedException();
  }

  private sealed class BlockingPngStream(byte[] content) : Stream
  {
    private readonly TaskCompletionSource blocked = new(
      TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource completed = new(
      TaskCreationOptions.RunContinuationsAsynchronously);
    private int readCount;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => content.Length;

    public override long Position
    {
      get => throw new NotSupportedException();
      set => throw new NotSupportedException();
    }

    public Task WaitUntilBlockedAsync() => blocked.Task;

    public void Complete() => completed.TrySetResult();

    public override int Read(byte[] buffer, int offset, int count) =>
      throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(
      Memory<byte> buffer,
      CancellationToken cancellationToken = default)
    {
      if (Interlocked.Increment(ref readCount) == 1)
      {
        content.AsSpan().CopyTo(buffer.Span);
        return content.Length;
      }
      blocked.TrySetResult();
      await completed.Task.WaitAsync(cancellationToken);
      return 0;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) =>
      throw new NotSupportedException();

    public override void SetLength(long value) =>
      throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
      throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
      if (disposing)
      {
        completed.TrySetResult();
      }
      base.Dispose(disposing);
    }
  }
}
