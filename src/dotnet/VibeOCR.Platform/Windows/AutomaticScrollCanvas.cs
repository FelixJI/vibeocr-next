using System.Runtime.InteropServices;

namespace VibeOCR.Platform.Windows;

/// <summary>Locates viewport movements in document coordinates. Captured pixels and coverage
/// are independent so a transparent source pixel is distinguishable from unvisited space.</summary>
internal sealed class AutomaticScrollCanvas
{
  private static readonly (int X, int Y)[] Steps =
  [
    (0, 1), (0, -1), (1, 0), (-1, 0),
  ];

  private PhysicalRectangle _viewport, _bounds, _storage;
  private CapturedFrame _canvas;
  private byte[] _covered;
  // A stitched viewport no longer contains the fixed toolbar at its original position.
  private CapturedFrame? _lastVerticalView;
  public int Width => _bounds.Width;
  public int Height => _bounds.Height;
  public int FrameCount { get; private set; } = 1;
  public ScrollCaptureDirection? LastDirection { get; private set; }

  public AutomaticScrollCanvas(CapturedFrame first)
  {
    _viewport = _bounds = _storage = new(0, 0, first.Width, first.Height);
    if (Math.Max(first.Width, first.Height) < 64)
      throw new ArgumentOutOfRangeException(nameof(first), "A scrollable axis must contain at least 64 pixels.");
    if (!HasUsableTexture(first, CancellationToken.None))
      throw new InvalidDataException("The first frame has no variation along a scrollable axis.");
    _canvas = Allocate(_storage);
    Copy(first, 0, 0, _canvas, 0, 0, first.Width, first.Height, CancellationToken.None);
    _covered = new byte[first.Width * first.Height];
    Array.Fill(_covered, (byte)1);
  }

  public ScrollAppendResult Append(CapturedFrame next, CancellationToken token, Action<int>? beforeCandidate)
  {
    if (_lastVerticalView is { } last && SameView(last, next, token)) return new(ScrollAppendStatus.Duplicate, 0);
    if (Matches(next, 0, 0, token)) return new(ScrollAppendStatus.Duplicate, 0);
    if (FrameCount >= VerticalScrollStitcher.MaximumFrames) return new(ScrollAppendStatus.LimitReached, 0);
    if (!HasUsableTexture(next, token)) return new(ScrollAppendStatus.LowTexture, 0);

    ScrollAppendStatus found = FindAxisOffset(next, token, beforeCandidate, out int dx, out int dy);
    if (found == ScrollAppendStatus.NoOverlap && next.Width >= 64 && next.Height >= 64)
      found = FindDiagonalOffset(next, token, out dx, out dy);
    if (found == ScrollAppendStatus.NoOverlap && next.Height >= 64)
      return TryExtendVertical(next, token);
    if (found != ScrollAppendStatus.Added) return new(found, 0);
    var overlap = new PhysicalRectangle(Math.Max(-dx, 0), Math.Max(-dy, 0),
      next.Width - Math.Abs(dx), next.Height - Math.Abs(dy));
    if (!HasTexture(next, overlap, horizontal: dx != 0, token)) return new(ScrollAppendStatus.LowTexture, 0);

    var position = _viewport with { X = _viewport.X + dx, Y = _viewport.Y + dy };
    int left = Math.Min(_bounds.X, position.X), top = Math.Min(_bounds.Y, position.Y);
    var bounds = new PhysicalRectangle(left, top,
      Math.Max(_bounds.Right, position.Right) - left, Math.Max(_bounds.Bottom, position.Bottom) - top);
    if (!Fits(bounds)) return new(ScrollAppendStatus.LimitReached, 0);

    // The full overlap with the last viewport was verified above. A diagonal move can
    // expose two strips; their shared corner belongs to the full-width horizontal strip.
    Span<PhysicalRectangle> strips = stackalloc PhysicalRectangle[2];
    int count = 0;
    if (dy != 0)
      strips[count++] = new(position.X, dy > 0 ? _viewport.Bottom : position.Y, position.Width, Math.Abs(dy));
    if (dx != 0)
      strips[count++] = new(dx > 0 ? _viewport.Right : position.X, Math.Max(position.Y, _viewport.Y),
        Math.Abs(dx), position.Height - Math.Abs(dy));
    foreach (var strip in strips[..count])
      if (!MatchesCoveredStrip(next, position, strip, token)) return new(ScrollAppendStatus.NoOverlap, 0);
    bool horizontal = Math.Abs(dx) > Math.Abs(dy);
    int growth = horizontal ? bounds.Width - Width : bounds.Height - Height;
    Reserve(bounds, token);
    token.ThrowIfCancellationRequested();
    // The commit covers at most one viewport. Cancellation precedes the first visible write.
    foreach (var strip in strips[..count])
    {
      Copy(next, strip.X - position.X, strip.Y - position.Y, _canvas, strip.X - _storage.X, strip.Y - _storage.Y,
        strip.Width, strip.Height, CancellationToken.None);
      for (int y = strip.Y; y < strip.Bottom; y++) Coverage(strip.X, y, strip.Width).Fill(1);
    }
    _lastVerticalView = null;
    _bounds = bounds;
    _viewport = position;
    LastDirection = horizontal
      ? (dx < 0 ? ScrollCaptureDirection.Left : ScrollCaptureDirection.Right)
      : (dy < 0 ? ScrollCaptureDirection.Up : ScrollCaptureDirection.Down);
    FrameCount++;
    return new(ScrollAppendStatus.Added, growth);
  }

  private static bool SameView(CapturedFrame previous, CapturedFrame next, CancellationToken token)
  {
    for (int y = 0; y < next.Height; y++)
    {
      token.ThrowIfCancellationRequested();
      if (!Row(previous, 0, y, next.Width).SequenceEqual(Row(next, 0, y, next.Width))) return false;
    }
    return true;
  }

  // Only extend an exposed vertical edge. Revisits and multidirectional canvases
  // still require exact coverage checks, including the pixels outside the body.
  private ScrollAppendResult TryExtendVertical(CapturedFrame next, CancellationToken token)
  {
    int width = next.Width, height = next.Height;
    if (Width != width || (_viewport.Y != _bounds.Y && _viewport.Bottom != _bounds.Bottom))
      return new(ScrollAppendStatus.NoOverlap, 0);

    int inset = Math.Min(24, width / 16);
    int bodyWidth = width - 2 * inset;
    ReadOnlySpan<byte> Previous(int y) => _lastVerticalView is { } last
      ? Row(last, inset, y, bodyWidth)
      : Row(_canvas, _viewport.X - _storage.X + inset, _viewport.Y - _storage.Y + y, bodyWidth);
    ReadOnlySpan<byte> Current(int y) => Row(next, inset, y, bodyWidth);
    bool Same(int y) => Previous(y).SequenceEqual(Current(y));

    // Overlay scrollbars often fade after the wheel stops. Never turn that
    // repaint into a gap (or a nonzero offset on a repeating page).
    int unchanged = 0;
    while (unchanged < height && Same(unchanged))
    {
      token.ThrowIfCancellationRequested();
      unchanged++;
    }
    if (unchanged == height)
      return new(ScrollAppendStatus.Duplicate, 0);

    int top = Math.Min(unchanged, height / 4), end = height;
    while (height - end < height / 4 && Same(end - 1)) end--;
    int minimum = VerticalScrollStitcher.GetMinimumOverlap(height);
    int found = 0;
    foreach (int sign in new[] { 1, -1 })
    {
      // A changing pair of adjacent rows in the guaranteed overlap filters
      // candidates even on documents with large blank margins.
      int start = sign > 0 ? top : end - minimum;
      int anchor = start;
      while (anchor < start + minimum - 1 && Current(anchor).SequenceEqual(Current(anchor + 1))) anchor++;
      if (anchor == start + minimum - 1) continue;
      for (int distance = 1; distance <= end - top - minimum; distance++)
      {
        token.ThrowIfCancellationRequested();
        int shift = sign * distance;
        if (!Previous(anchor + shift).SequenceEqual(Current(anchor)) ||
            !Previous(anchor + shift + 1).SequenceEqual(Current(anchor + 1))) continue;
        int first = top + Math.Max(0, -shift), limit = end - Math.Max(0, shift);
        int row = first;
        while (row < limit && Previous(row + shift).SequenceEqual(Current(row)))
        {
          token.ThrowIfCancellationRequested();
          row++;
        }
        if (row != limit) continue;
        if (found != 0) return new(ScrollAppendStatus.Ambiguous, 0);
        found = shift;
      }
    }
    if (found == 0 || (found > 0 ? _viewport.Bottom != _bounds.Bottom : _viewport.Y != _bounds.Y))
      return new(ScrollAppendStatus.NoOverlap, 0);

    int growth = Math.Abs(found);
    var bounds = _bounds with { Y = _bounds.Y + Math.Min(0, found), Height = Height + growth };
    if (!Fits(bounds)) return new(ScrollAppendStatus.LimitReached, 0);
    var position = _viewport with { Y = _viewport.Y + found };
    // Replace the old footer (or header on upward scroll) with exposed rows
    // and retain just the outermost copy of that fixed edge.
    int sourceY = found > 0 ? end - growth : 0;
    int rows = found > 0 ? height - sourceY : top + growth;
    var snapshot = Allocate(position);
    Copy(next, 0, 0, snapshot, 0, 0, width, height, token);
    Reserve(bounds, token);
    token.ThrowIfCancellationRequested();
    Copy(snapshot, 0, sourceY, _canvas, position.X - _storage.X, position.Y + sourceY - _storage.Y,
      width, rows, CancellationToken.None);
    for (int y = 0; y < rows; y++) Coverage(position.X, position.Y + sourceY + y, width).Fill(1);
    _lastVerticalView = snapshot;
    _bounds = bounds;
    _viewport = position;
    LastDirection = found > 0 ? ScrollCaptureDirection.Down : ScrollCaptureDirection.Up;
    FrameCount++;
    return new(ScrollAppendStatus.Added, growth);
  }

  private ScrollAppendStatus FindAxisOffset(CapturedFrame next, CancellationToken token, Action<int>? beforeCandidate,
    out int dx, out int dy)
  {
    dx = dy = 0;
    foreach (var step in Steps)
    {
      int length = step.X == 0 ? next.Height : next.Width;
      if (length < 64) continue;
      int maximum = length - VerticalScrollStitcher.GetMinimumOverlap(length);
      for (int offset = 1; offset <= maximum; offset++)
      {
        beforeCandidate?.Invoke(offset);
        token.ThrowIfCancellationRequested();
        int x = offset * step.X, y = offset * step.Y;
        if (!Matches(next, x, y, token)) continue;
        if (dx != 0 || dy != 0) return ScrollAppendStatus.Ambiguous;
        (dx, dy) = (x, y);
      }
    }
    return dx != 0 || dy != 0 ? ScrollAppendStatus.Added : ScrollAppendStatus.NoOverlap;
  }

  // A patch in the guaranteed overlap of a quadrant must reappear at its exact offset
  // in the previous viewport. Search just its bounded rows, then verify complete rectangles.
  private ScrollAppendStatus FindDiagonalOffset(CapturedFrame next, CancellationToken token, out int dx, out int dy)
  {
    int maxX = Math.Min(128, next.Width / 4), maxY = Math.Min(128, next.Height / 4);
    int canvasX = _viewport.X - _storage.X, canvasY = _viewport.Y - _storage.Y;
    // Cap full-rectangle verifications by both candidate count and total pixel comparisons.
    int remaining = Math.Min(32, 4 * VerticalScrollStitcher.MaximumPixels / (next.Width * next.Height));
    bool weak = false;
    dx = dy = 0;
    for (int sx = -1; sx <= 1; sx += 2)
      for (int sy = -1; sy <= 1; sy += 2)
      {
        var shared = new PhysicalRectangle(sx < 0 ? maxX : 0, sy < 0 ? maxY : 0,
          next.Width - maxX, next.Height - maxY);
        if (!TryFindAnchors(next, shared, token, out var across, out var down))
        {
          weak = true;
          continue;
        }
        ReadOnlySpan<uint> needle = Pixels(next, across.X, across.Y, AnchorPixels);
        int firstX = sx < 0 ? -maxX : 1;
        for (int row = 1; row <= maxY; row++)
        {
          token.ThrowIfCancellationRequested();
          int y = sy * row;
          ReadOnlySpan<uint> search = Pixels(_canvas, canvasX + across.X + firstX, canvasY + across.Y + y,
            maxX + AnchorPixels - 1);
          int start = 0;
          while (start < maxX)
          {
            int hit = search[start..].IndexOf(needle);
            if (hit < 0) break;
            int x = firstX + start + hit;
            start += hit + 1;
            if (!VerticalAnchorMatches(next, down, x, y)) continue;
            if (--remaining < 0) return ScrollAppendStatus.Ambiguous;
            if (!Matches(next, x, y, token)) continue;
            if (dx != 0) return ScrollAppendStatus.Ambiguous;
            (dx, dy) = (x, y);
          }
        }
      }
    // A quadrant lacking anchors leaves another placement unproved. Keep the known canvas
    // available for gap recovery even when this particular frame cannot be located.
    if (weak && dx != 0) return ScrollAppendStatus.Ambiguous;
    return dx == 0 ? ScrollAppendStatus.NoOverlap : ScrollAppendStatus.Added;
  }

  private const int AnchorPixels = 8;

  private static ReadOnlySpan<uint> Pixels(CapturedFrame frame, int x, int y, int width) =>
    MemoryMarshal.Cast<byte, uint>(Row(frame, x, y, width));

  private static bool TryFindAnchors(CapturedFrame frame, PhysicalRectangle shared, CancellationToken token,
    out PhysicalPoint across, out PhysicalPoint down)
  {
    across = down = new(-1, -1);
    for (int y = shared.Y; y < shared.Bottom; y++)
    {
      token.ThrowIfCancellationRequested();
      ReadOnlySpan<uint> row = Pixels(frame, shared.X, y, shared.Width);
      if (across.X < 0)
      {
        int change = row.IndexOfAnyExcept(row[0]);
        if (change >= 0) across = new(shared.X + Math.Min(change - 1, shared.Width - AnchorPixels), y);
      }
      if (down.X < 0 && y > shared.Y)
      {
        ReadOnlySpan<uint> above = Pixels(frame, shared.X, y - 1, shared.Width);
        if (!row.SequenceEqual(above))
        {
          int x = 0;
          while (row[x] == above[x]) x++;
          down = new(shared.X + x, y - 1);
        }
      }
      if (across.X >= 0 && down.X >= 0) return true;
    }
    return false;
  }

  private bool VerticalAnchorMatches(CapturedFrame next, PhysicalPoint anchor, int dx, int dy)
  {
    int x = _viewport.X - _storage.X + anchor.X + dx, y = _viewport.Y - _storage.Y + anchor.Y + dy;
    return Pixels(_canvas, x, y, 1)[0] == Pixels(next, anchor.X, anchor.Y, 1)[0] &&
      Pixels(_canvas, x, y + 1, 1)[0] == Pixels(next, anchor.X, anchor.Y + 1, 1)[0];
  }

  private static bool HasUsableTexture(CapturedFrame frame, CancellationToken token)
  {
    var all = new PhysicalRectangle(0, 0, frame.Width, frame.Height);
    return (frame.Height >= 64 && HasTexture(frame, all, horizontal: false, token)) ||
      (frame.Width >= 64 && HasTexture(frame, all, horizontal: true, token));
  }

  private static bool HasTexture(CapturedFrame frame, PhysicalRectangle region, bool horizontal, CancellationToken token)
  {
    ReadOnlySpan<byte> first = Row(frame, region.X, region.Y, region.Width);
    for (int y = region.Y; y < region.Bottom; y++)
    {
      token.ThrowIfCancellationRequested();
      ReadOnlySpan<byte> row = Row(frame, region.X, y, region.Width);
      if (horizontal ? !row[4..].SequenceEqual(row[..^4]) : !row.SequenceEqual(first)) return true;
    }
    return false;
  }

  private bool Matches(CapturedFrame next, int dx, int dy, CancellationToken token)
  {
    int width = next.Width - Math.Abs(dx), height = next.Height - Math.Abs(dy);
    int previousX = _viewport.X - _storage.X + Math.Max(dx, 0);
    int previousY = _viewport.Y - _storage.Y + Math.Max(dy, 0);
    int nextX = Math.Max(-dx, 0), nextY = Math.Max(-dy, 0);

    bool SameRow(int y) => Row(_canvas, previousX, previousY + y, width)
      .SequenceEqual(Row(next, nextX, nextY + y, width));
    for (int sample = 0; sample < 7; sample++)
      if (!SameRow(sample * (height - 1) / 6)) return false;
    for (int y = 0; y < height; y++)
    {
      token.ThrowIfCancellationRequested();
      if (!SameRow(y)) return false;
    }
    return true;
  }

  private bool MatchesCoveredStrip(CapturedFrame next, PhysicalRectangle position, PhysicalRectangle strip,
    CancellationToken token)
  {
    if (SmartScreenCandidates.Intersect(strip, _bounds) is not { } intersection) return true;
    for (int y = intersection.Y; y < intersection.Bottom; y++)
    {
      token.ThrowIfCancellationRequested();
      int x = intersection.X;
      while (x < intersection.Right)
      {
        ReadOnlySpan<byte> mask = Coverage(x, y, intersection.Right - x);
        int start = mask.IndexOf((byte)1);
        if (start < 0) break;
        x += start;
        mask = mask[start..];
        int end = mask.IndexOf((byte)0);
        int length = end < 0 ? mask.Length : end;
        if (!Row(_canvas, x - _storage.X, y - _storage.Y, length)
            .SequenceEqual(Row(next, x - position.X, y - position.Y, length))) return false;
        x += length;
      }
    }
    return true;
  }

  private Span<byte> Coverage(int x, int y, int width) =>
    _covered.AsSpan((y - _storage.Y) * _storage.Width + x - _storage.X, width);

  // Reserve some room on the growing side to avoid reallocating the canvas on each wheel tick.
  // When this would exceed the product budget, allocate the exact verified bounds.
  private void Reserve(PhysicalRectangle bounds, CancellationToken token)
  {
    int left = Math.Min(bounds.X, _storage.X), top = Math.Min(bounds.Y, _storage.Y);
    int right = Math.Max(bounds.Right, _storage.Right), bottom = Math.Max(bounds.Bottom, _storage.Bottom);
    if (left == _storage.X && top == _storage.Y && right == _storage.Right && bottom == _storage.Bottom) return;
    if (left < _storage.X) left = Math.Min(left, _storage.X - _storage.Width / 2);
    if (right > _storage.Right) right = Math.Max(right, _storage.Right + _storage.Width / 2);
    if (top < _storage.Y) top = Math.Min(top, _storage.Y - _storage.Height / 2);
    if (bottom > _storage.Bottom) bottom = Math.Max(bottom, _storage.Bottom + _storage.Height / 2);
    var storage = new PhysicalRectangle(left, top, right - left, bottom - top);
    if (!Fits(storage)) storage = bounds;
    CapturedFrame canvas = Allocate(storage);
    Array.Fill(canvas.Pixels, byte.MaxValue); // Unvisited areas export as white, including through BI_RGB.
    byte[] covered = new byte[storage.Width * storage.Height];
    int fromX = _bounds.X - _storage.X, fromY = _bounds.Y - _storage.Y;
    int toX = _bounds.X - storage.X, toY = _bounds.Y - storage.Y;
    Copy(_canvas, fromX, fromY, canvas, toX, toY, Width, Height, token);
    for (int y = 0; y < Height; y++)
    {
      token.ThrowIfCancellationRequested();
      Coverage(_bounds.X, _bounds.Y + y, Width).CopyTo(covered.AsSpan((toY + y) * storage.Width + toX, Width));
    }
    (_canvas, _covered, _storage) = (canvas, covered, storage);
  }

  public CapturedFrame Render(int maximumDimension, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    double scale = Math.Min(1.0, (double)maximumDimension / Math.Max(Width, Height));
    int width = Math.Max(1, (int)Math.Round(Width * scale));
    int height = Math.Max(1, (int)Math.Round(Height * scale));
    var result = new CapturedFrame(new byte[width * height * 4], width, height, width * 4, "BGRA8");
    int left = _bounds.X - _storage.X, top = _bounds.Y - _storage.Y;
    if (width == Width && height == Height) Copy(_canvas, left, top, result, 0, 0, width, height, token);
    else
    {
      for (int y = 0; y < height; y++)
      {
        token.ThrowIfCancellationRequested();
        int sourceY = top + y * Height / height;
        for (int x = 0; x < width; x++)
          Row(_canvas, left + x * Width / width, sourceY, 1).CopyTo(Row(result, x, y, 1));
      }
    }
    return result;
  }

  private static CapturedFrame Allocate(PhysicalRectangle size) =>
    new(new byte[size.Width * size.Height * 4], size.Width, size.Height, size.Width * 4, "BGRA8");

  private static bool Fits(PhysicalRectangle size) =>
    size.Width <= VerticalScrollStitcher.MaximumDimension && size.Height <= VerticalScrollStitcher.MaximumDimension &&
    (long)size.Width * size.Height <= VerticalScrollStitcher.MaximumPixels;

  private static Span<byte> Row(CapturedFrame frame, int x, int y, int width) =>
    frame.Pixels.AsSpan(y * frame.Stride + x * 4, width * 4);

  private static void Copy(CapturedFrame from, int x, int y, CapturedFrame to, int toX, int toY,
    int width, int height, CancellationToken token)
  {
    for (int row = 0; row < height; row++)
    {
      token.ThrowIfCancellationRequested();
      Row(from, x, y + row, width).CopyTo(Row(to, toX, toY + row, width));
    }
  }
}