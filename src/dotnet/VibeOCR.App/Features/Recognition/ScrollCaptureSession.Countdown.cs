using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace VibeOCR.App.Features.Recognition;

internal static partial class ScrollCaptureSession
{
  internal sealed partial class Session
  {
    private const int DeadlineWarningSeconds = 30;
    private const int AutoFinishWarningMs = 10_000;
    private TextBlock _timeText = null!;
    private DispatcherQueueTimer? _countdownTimer;
    private int _secondsLeft = ScrollCaptureState.TotalTimeoutMs / 1000;

    private Grid CreateProgressRow()
    {
      _timeText = new TextBlock
      {
        Text = $"总时限 {_secondsLeft / 60} 分钟",
        FontSize = 12,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
      };
      AutomationProperties.SetAutomationId(_timeText, "scroll-capture-time");
      var progress = new Grid { ColumnSpacing = 10 };
      progress.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
      progress.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
      Grid.SetColumn(_statusText, 1);
      progress.Children.Add(_timeText);
      progress.Children.Add(_statusText);
      return progress;
    }

    private void StartCountdown()
    {
      _countdownTimer = _window.DispatcherQueue.CreateTimer();
      _countdownTimer.Interval = TimeSpan.FromMilliseconds(250);
      _countdownTimer.Tick += OnCountdownTick;
      _countdownTimer.Start();
      RefreshCountdown();
    }

    private void OnCountdownTick(DispatcherQueueTimer sender, object args)
    {
      if (ReferenceEquals(sender, _countdownTimer)) RefreshCountdown();
    }

    // 只刷新显示。采集、暂停与纠偏始终共用状态机的起点，截止与交付由原有流程裁决。
    private void RefreshCountdown()
    {
      if (_countdownTimer is null) return;
      lock (_state.Gate)
      {
        if (_closed || !_state.IsActive)
        {
          StopCountdown();
          return;
        }
        long elapsed = Math.Clamp(_state.ElapsedMilliseconds, 0, ScrollCaptureState.TotalTimeoutMs);
        int seconds = (int)((ScrollCaptureState.TotalTimeoutMs - elapsed + 999) / 1000);
        _secondsLeft = Math.Min(_secondsLeft, seconds);
        string time = $"剩余 {_secondsLeft / 60:00}:{_secondsLeft % 60:00}";
        if (_secondsLeft > 0 && _state.AutoFinishAtElapsedMs is long finishAt &&
            finishAt < ScrollCaptureState.TotalTimeoutMs && finishAt - elapsed <= AutoFinishWarningMs)
        {
          long idleSeconds = (finishAt - elapsed + 999) / 1000;
          time += idleSeconds > 0 ? $" · 无新增，{idleSeconds} 秒后自动完成" : " · 无新增，即将自动完成";
        }
        else if (_secondsLeft is > 0 and <= DeadlineWarningSeconds) time += " · " + DeadlineHint();
        if (_timeText.Text != time) _timeText.Text = time;
      }
    }

    private string DeadlineHint()
    {
      if (_state.Review is { } review)
      {
        if (_state.HasCorrection) return "正在校验";
        if (!_confirmButton.IsEnabled) return "预览加载中";
        if (review.Segment is not null) return "请核对选段";
        if (review.Pending is not null) return "请核对位移";
        return "请核对预览";
      }
      if (_state.OverlapMissing) return "请向回滚动";
      // 收尾采样仍可能进入复核或遇到缺帧，优先告知用户当前需要的操作。
      if (_state.FinishRequested) return "正在收尾";
      return _state.CanFinish && _finishButton.IsEnabled ? "请尽快完成" : "即将超时";
    }

    private void StopCountdown()
    {
      if (_countdownTimer is not { } timer) return;
      _countdownTimer = null;
      timer.Stop();
      timer.Tick -= OnCountdownTick;
    }
  }
}
