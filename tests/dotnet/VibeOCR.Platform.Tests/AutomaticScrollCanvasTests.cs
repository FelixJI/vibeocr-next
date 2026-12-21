using VibeOCR.Platform.Windows;
using Xunit;

namespace VibeOCR.Platform.Tests;

public sealed class AutomaticScrollCanvasTests
{
  private static CancellationToken Token => TestContext.Current.CancellationToken;

  // A document with independently identifiable x/y and transparent as well as opaque pixels.
  private static CapturedFrame Document(int width, int height)
  {
    var frame = new CapturedFrame(new byte[width * height * 4], width, height, width * 4, "BGRA8");
    for (int y = 0; y < height; y++)
      for (int x = 0; x < width; x++)
      {
        int index = y * frame.Stride + x * 4;
        frame.Pixels[index] = (byte)x;
        frame.Pixels[index + 1] = (byte)y;
        frame.Pixels[index + 2] = (byte)(x >> 8);
        frame.Pixels[index + 3] = (byte)((y >> 8) ^ ((x & 1) * 255));
      }
    return frame;
  }

  private static CapturedFrame Crop(CapturedFrame document, int x, int y, int width = 72, int height = 72,
    int padding = 0)
  {
    int stride = width * 4 + padding;
    var frame = new CapturedFrame(new byte[stride * height], width, height, stride, "BGRA8");
    for (int row = 0; row < height; row++)
      document.Pixels.AsSpan((y + row) * document.Stride + x * 4, width * 4)
        .CopyTo(frame.Pixels.AsSpan(row * stride));
    return frame;
  }

  [Theory]
  [InlineData(true, false)]
  [InlineData(false, true)]
  [InlineData(true, true)]
  public void WheelStepKeepsDocumentContinuous(bool fixedEdges, bool scrollbar)
  {
    var document = Document(320, 600);
    CapturedFrame View(int top)
    {
      var frame = Crop(document, 0, top, 320, 400);
      if (fixedEdges)
      {
        frame.Pixels.AsSpan(0, 32 * frame.Stride).Fill(32);
        frame.Pixels.AsSpan(380 * frame.Stride).Fill(77);
      }
      if (!scrollbar) return frame;
      for (int y = 32; y < 380; y++)
        frame.Pixels.AsSpan(y * frame.Stride + 308 * 4, 48).Fill((byte)(y - top));
      return frame;
    }

    var stitcher = new VerticalScrollStitcher(View(0), ScrollCaptureDirection.Auto);
    foreach (int top in new[] { 80, 160 })
      Assert.Equal(new ScrollAppendResult(ScrollAppendStatus.Added, 80), stitcher.Append(View(top), Token));
    Assert.Equal(ScrollAppendStatus.Duplicate, stitcher.Append(View(160), Token).Status);
    if (scrollbar)
    {
      var faded = View(160);
      for (int y = 32; y < 380; y++)
        faded.Pixels.AsSpan(y * faded.Stride + 308 * 4, 48).Fill(255);
      Assert.Equal(ScrollAppendStatus.Duplicate, stitcher.Append(faded, Token).Status);
    }
    var result = stitcher.BuildFrame(Token);
    Assert.Equal(560, result.Height);
    Assert.Equal(Crop(document, 0, 32, 308, 508).Pixels, Crop(result, 0, 32, 308, 508).Pixels);
    Assert.Equal(View(160).Pixels[(380 * result.Stride)..], result.Pixels[(540 * result.Stride)..]);
  }

  [Fact]
  public void FixedHeaderCannotHideChangedBodyOrInventRowsOnUpwardScroll()
  {
    var document = Document(320, 600);
    CapturedFrame View(int top)
    {
      var frame = Crop(document, 0, top, 320, 400);
      frame.Pixels.AsSpan(0, 32 * frame.Stride).Fill(32);
      return frame;
    }
    var stitcher = new VerticalScrollStitcher(View(80), ScrollCaptureDirection.Auto);
    var changed = View(0);
    changed.Pixels[200 * changed.Stride + 100 * 4] ^= 1;
    Assert.Equal(ScrollAppendStatus.NoOverlap, stitcher.Append(changed, Token).Status);
    Assert.Equal(1, stitcher.FrameCount);
    Assert.Equal(new ScrollAppendResult(ScrollAppendStatus.Added, 80), stitcher.Append(View(0), Token));
    var result = stitcher.BuildFrame(Token);
    Assert.Equal(Crop(document, 0, 32, 320, 448).Pixels, Crop(result, 0, 32, 320, 448).Pixels);
  }

  [Fact]
  public void AutoFollowsFourDirectionsAndRevisitsWithoutDuplicatingPixels()
  {
    CapturedFrame document = Document(140, 140);
    (int X, int Y, ScrollCaptureDirection Direction, int Growth)[] path =
    [
      (20, 40, ScrollCaptureDirection.Down, 20), (40, 40, ScrollCaptureDirection.Right, 20),
      (40, 30, ScrollCaptureDirection.Up, 0), (40, 10, ScrollCaptureDirection.Up, 10),
      (5, 10, ScrollCaptureDirection.Left, 15), (5, 25, ScrollCaptureDirection.Down, 0),
    ];
    var stitcher = new VerticalScrollStitcher(Crop(document, 20, 20, padding: 12), ScrollCaptureDirection.Auto);
    Assert.Null(stitcher.LastDirection);
    foreach (var step in path)
    {
      var next = Crop(document, step.X, step.Y, padding: 8);
      Assert.Equal(new ScrollAppendResult(ScrollAppendStatus.Added, step.Growth), stitcher.Append(next, Token));
      Assert.Equal(step.Direction, stitcher.LastDirection);
      Array.Fill(next.Pixels, (byte)0xDC);
    }
    Assert.Equal(1 + path.Length, stitcher.FrameCount);

    // Bounding rectangle is [5,112) × [10,112); only pixels witnessed in a viewport are copied.
    CapturedFrame expected = Crop(document, 5, 10, 107, 102);
    var positions = path.Select(p => (p.X, p.Y)).Prepend((X: 20, Y: 20)).ToArray();
    for (int y = 0; y < expected.Height; y++)
      for (int x = 0; x < expected.Width; x++)
        if (!positions.Any(p => x + 5 >= p.X && x + 5 < p.X + 72 && y + 10 >= p.Y && y + 10 < p.Y + 72))
          expected.Pixels.AsSpan(y * expected.Stride + x * 4, 4).Fill(255);
    CapturedFrame result = stitcher.BuildFrame(Token);
    Assert.Equal((expected.Width, expected.Height), (result.Width, result.Height));
    Assert.Equal(expected.Pixels, result.Pixels);
    Array.Fill(result.Pixels, (byte)0);
    CapturedFrame preview = stitcher.BuildPreview(37, Token);
    Assert.Equal(37, preview.Width);
    for (int y = 0; y < preview.Height; y++)
      for (int x = 0; x < preview.Width; x++)
      {
        int pos = y * expected.Height / preview.Height * expected.Stride + x * expected.Width / preview.Width * 4;
        Assert.True(preview.Pixels.AsSpan(y * preview.Stride + x * 4, 4).SequenceEqual(expected.Pixels.AsSpan(pos, 4)));
      }
  }

  [Fact]
  public void ReturnTripRejectsChangedPreviouslySeenPixelAndKeepsAnchor()
  {
    CapturedFrame document = Document(72, 144);
    var stitcher = new VerticalScrollStitcher(Crop(document, 0, 20), ScrollCaptureDirection.Auto);
    Assert.Equal(ScrollAppendStatus.Added, stitcher.Append(Crop(document, 0, 40), Token).Status);
    var back = Crop(document, 0, 25);
    // At x=0 alpha is zero. This pixel lies above the previous viewport, inside the original one.
    back.Pixels[0] ^= 8;
    Assert.Equal(ScrollAppendStatus.NoOverlap, stitcher.Append(back, Token).Status);
    Assert.Equal(2, stitcher.FrameCount);
    Assert.Equal(ScrollCaptureDirection.Down, stitcher.LastDirection);
    Assert.Equal(Crop(document, 0, 20, 72, 92).Pixels, stitcher.BuildFrame(Token).Pixels);
    back.Pixels[0] ^= 8;
    Assert.Equal(new ScrollAppendResult(ScrollAppendStatus.Added, 0), stitcher.Append(back, Token));
    Assert.Equal(ScrollAppendStatus.Duplicate, stitcher.Append(Crop(document, 0, 25, padding: 8), Token).Status);
  }

  [Fact]
  public void MultipleAxesWithIdenticalOverlapAreAmbiguous()
  {
    CapturedFrame tiled = Document(100, 100);
    for (int y = 0; y < tiled.Height; y++)
      for (int x = 0; x < tiled.Width; x++)
        tiled.Pixels.AsSpan(y * tiled.Stride + x * 4, 4).Fill((byte)(x + y));
    var first = Crop(tiled, 0, 0);
    var stitcher = new VerticalScrollStitcher(first, ScrollCaptureDirection.Auto);
    Assert.Equal(ScrollAppendStatus.Ambiguous, stitcher.Append(Crop(tiled, 10, 0), Token).Status);
    Assert.Equal(1, stitcher.FrameCount);
    Assert.Null(stitcher.LastDirection);
    Assert.Equal(first.Pixels, stitcher.BuildFrame(Token).Pixels);
    Assert.Equal(0, stitcher.MaximumOffset);
    Assert.Throws<ArgumentOutOfRangeException>(() => stitcher.AppendWithOffset(Crop(tiled, 10, 0), 10, Token));
    Assert.Throws<ArgumentException>(() => new VerticalScrollStitcher(first, ScrollCaptureDirection.Auto, 2));
  }

  [Fact]
  public void FlatAndOversizedDiagonalFramesRejectAndCancellationLeavesStateIntact()
  {
    CapturedFrame document = Document(110, 110);
    CapturedFrame first = Crop(document, 0, 0);
    var stitcher = new VerticalScrollStitcher(first, ScrollCaptureDirection.Auto);
    CapturedFrame flat = Crop(document, 0, 0);
    Array.Clear(flat.Pixels);
    Assert.Throws<InvalidDataException>(() => new VerticalScrollStitcher(flat, ScrollCaptureDirection.Auto));
    Assert.Equal(ScrollAppendStatus.LowTexture, stitcher.Append(flat, Token).Status);
    Assert.Equal(ScrollAppendStatus.NoOverlap, stitcher.Append(Crop(document, 19, 5), Token).Status);
    using var cancelled = new CancellationTokenSource();
    var right = Crop(document, 20, 0);
    Assert.Throws<OperationCanceledException>(() => stitcher.AppendCore(right, cancelled.Token, offset =>
    {
      if (offset == 3) cancelled.Cancel();
    }));
    Assert.Throws<OperationCanceledException>(() => stitcher.BuildPreview(12, cancelled.Token));
    Assert.Equal(1, stitcher.FrameCount);
    Assert.Equal(first.Pixels, stitcher.BuildFrame(Token).Pixels);
    Assert.Equal(ScrollAppendStatus.Added, stitcher.Append(right, Token).Status);
  }

  [Theory]
  [InlineData(12, 7, ScrollCaptureDirection.Right)]
  [InlineData(-12, 7, ScrollCaptureDirection.Left)]
  [InlineData(6, -14, ScrollCaptureDirection.Up)]
  [InlineData(-18, 18, ScrollCaptureDirection.Down)]
  public void DiagonalPanCopiesTwoExposedStripsAndPreservesSemitransparentPixels(
    int dx, int dy, ScrollCaptureDirection direction)
  {
    CapturedFrame document = Document(130, 130);
    for (int i = 3; i < document.Pixels.Length; i += 4) document.Pixels[i] = 128;
    var stitcher = new VerticalScrollStitcher(Crop(document, 25, 25), ScrollCaptureDirection.Auto);
    var next = Crop(document, 25 + dx, 25 + dy, padding: 4);
    Assert.Equal(new ScrollAppendResult(ScrollAppendStatus.Added, Math.Max(Math.Abs(dx), Math.Abs(dy))),
      stitcher.Append(next, Token));
    Assert.Equal(direction, stitcher.LastDirection);
    int left = Math.Min(25, 25 + dx), top = Math.Min(25, 25 + dy);
    var expected = Crop(document, left, top, 72 + Math.Abs(dx), 72 + Math.Abs(dy));
    for (int y = 0; y < expected.Height; y++)
      for (int x = 0; x < expected.Width; x++)
      {
        int worldX = left + x, worldY = top + y;
        bool first = worldX >= 25 && worldX < 97 && worldY >= 25 && worldY < 97;
        bool second = worldX >= 25 + dx && worldX < 97 + dx && worldY >= 25 + dy && worldY < 97 + dy;
        if (!first && !second) expected.Pixels.AsSpan(y * expected.Stride + x * 4, 4).Fill(255);
      }
    Assert.Equal(expected.Pixels, stitcher.BuildFrame(Token).Pixels);
  }

  [Theory]
  [InlineData(30, 3)]
  [InlineData(3, 30)]
  public void DiagonalReturnChecksBothExposedStripsBeforeWritingEither(int x, int y)
  {
    CapturedFrame document = Document(100, 100);
    var first = Crop(document, 10, 10);
    var stitcher = new VerticalScrollStitcher(first, ScrollCaptureDirection.Auto);
    Assert.Equal(ScrollAppendStatus.Added, stitcher.Append(Crop(document, 22, 18), Token).Status);
    byte[] expected = stitcher.BuildFrame(Token).Pixels;
    first.Pixels[y * first.Stride + x * 4 + 3] ^= 1;
    Assert.Equal(ScrollAppendStatus.NoOverlap, stitcher.Append(first, Token).Status);
    Assert.Equal(2, stitcher.FrameCount);
    Assert.Equal(ScrollCaptureDirection.Right, stitcher.LastDirection);
    Assert.Equal(expected, stitcher.BuildFrame(Token).Pixels);
    first.Pixels[y * first.Stride + x * 4 + 3] ^= 1;
    Assert.Equal(new ScrollAppendResult(ScrollAppendStatus.Added, 0), stitcher.Append(first, Token));
  }

  [Fact]
  public void DiagonalTileRepeatsRejectEvenWhenNeitherSingleAxisMatches()
  {
    CapturedFrame document = Document(100, 100);
    for (int y = 0; y < document.Height; y++)
      for (int x = 0; x < document.Width; x++)
      {
        int index = y * document.Stride + x * 4;
        document.Pixels[index] = (byte)(x % 11);
        document.Pixels[index + 1] = (byte)(y % 13);
        document.Pixels[index + 3] = 128;
      }
    var stitcher = new VerticalScrollStitcher(Crop(document, 0, 0), ScrollCaptureDirection.Auto);
    Assert.Equal(ScrollAppendStatus.Ambiguous, stitcher.Append(Crop(document, 3, 5), Token).Status);
    Assert.Equal(1, stitcher.FrameCount);
    Assert.Null(stitcher.LastDirection);
  }

  [Fact]
  public void DiagonalOffsetsUseBothRelativeAndAbsoluteBounds()
  {
    CapturedFrame document = Document(650, 650);
    var first = Crop(document, 0, 0, 520, 520);
    var stitcher = new VerticalScrollStitcher(first, ScrollCaptureDirection.Auto);
    Assert.Equal(ScrollAppendStatus.NoOverlap, stitcher.Append(Crop(document, 129, 20, 520, 520), Token).Status);
    Assert.Equal(ScrollAppendStatus.Added, stitcher.Append(Crop(document, 128, 20, 520, 520), Token).Status);
  }

  [Fact]
  public void DiagonalBoundingBoxRejectsCombinedGrowthThatNeitherAxisAloneWouldExceed()
  {
    CapturedFrame document = Document(2040, 3940);
    var first = Crop(document, 0, 0, 2000, 3900);
    var stitcher = new VerticalScrollStitcher(first, ScrollCaptureDirection.Auto);
    Assert.Equal(ScrollAppendStatus.LimitReached, stitcher.Append(Crop(document, 40, 40, 2000, 3900), Token).Status);
    Assert.Equal((2000, 3900, 1), (stitcher.Width, stitcher.Height, stitcher.FrameCount));
    Assert.Equal(ScrollAppendStatus.Added, stitcher.Append(Crop(document, 40, 0, 2000, 3900), Token).Status);
  }

  [Fact]
  public void ReturnTripsCountTowardsFrameLimit()
  {
    CapturedFrame document = Document(73, 72);
    var left = Crop(document, 0, 0);
    var right = Crop(document, 1, 0);
    var stitcher = new VerticalScrollStitcher(left, ScrollCaptureDirection.Auto);
    for (int i = 1; i < VerticalScrollStitcher.MaximumFrames; i++)
      Assert.Equal(ScrollAppendStatus.Added, stitcher.Append(i % 2 == 0 ? left : right, Token).Status);
    Assert.Equal(ScrollAppendStatus.LimitReached, stitcher.Append(left, Token).Status);
    Assert.Equal(ScrollAppendStatus.Duplicate, stitcher.Append(right, Token).Status);
    Assert.Equal(document.Pixels, stitcher.BuildFrame(Token).Pixels);
  }

  [Theory]
  [InlineData(32768, 32)]
  [InlineData(4000, 2000)]
  public void BoundingRectangleHonorsDimensionAndAreaLimits(int width, int height)
  {
    CapturedFrame document = Document(width + 1, height);
    var first = Crop(document, 0, 0, width, height);
    var stitcher = new VerticalScrollStitcher(first, ScrollCaptureDirection.Auto);
    Assert.Equal(ScrollAppendStatus.LimitReached, stitcher.Append(Crop(document, 1, 0, width, height), Token).Status);
    Assert.Equal(1, stitcher.FrameCount);
    Assert.Equal((width, height), (stitcher.Width, stitcher.Height));
  }
}