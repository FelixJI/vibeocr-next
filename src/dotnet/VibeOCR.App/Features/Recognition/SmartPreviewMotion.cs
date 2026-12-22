using VibeOCR.Platform.Windows;

namespace VibeOCR.App.Features.Recognition;

/// <summary>悬停按逻辑像素防抖，动画只影响绘制，不修改截图坐标。</summary>
internal sealed class SmartPreviewMotion
{
  private const int SettleMs = 65;
  private const int TransitionMs = 100;
  private LogicalPoint? _anchor;
  private LogicalPoint? _pending;
  private long _pendingSince;
  private PhysicalRectangle? _from;
  private PhysicalRectangle? _target;
  private long _started;

  public bool Pending => _pending is not null;
  public bool Animating => _from is not null;

  public void CancelPending() => _pending = null;

  public bool ShouldProbe(LogicalPoint point, long now, bool immediate = false, bool outside = false)
  {
    // 相对上次实际识别的位置累计位移，慢移也能离开容差区。
    if (!immediate && _anchor is { } anchor)
    {
      if (!outside && Near(point, anchor, 6))
      {
        CancelPending();
        return false;
      }
      if (_pending is not { } pending || !Near(point, pending, 3))
      {
        _pending = point;
        _pendingSince = now;
      }
      if (now - _pendingSince < SettleMs) return false;
    }
    CancelPending();
    _anchor = point;
    return true;
  }

  private static bool Near(LogicalPoint a, LogicalPoint b, double radius) =>
    Math.Abs(a.X - b.X) <= radius && Math.Abs(a.Y - b.Y) <= radius;

  public PhysicalRectangle? Frame(PhysicalRectangle? target, long now, bool animate)
  {
    if (!animate || target is null || _target is null)
    {
      _from = null;
      _target = target;
      return target;
    }
    if (_target != target)
    {
      _from = Current(_target.Value, now);
      _target = target;
      _started = now;
    }
    return Current(target.Value, now);
  }

  private PhysicalRectangle Current(PhysicalRectangle end, long now)
  {
    if (_from is not { } start || now - _started >= TransitionMs)
    {
      _from = null;
      return end;
    }
    double remaining = 1 - (now - _started) / (double)TransitionMs;
    double weight = remaining * remaining * remaining;
    int Blend(int a, int b) => (int)Math.Round(b + (a - b) * weight);
    return new(Blend(start.X, end.X), Blend(start.Y, end.Y),
      Blend(start.Width, end.Width), Blend(start.Height, end.Height));
  }
}
