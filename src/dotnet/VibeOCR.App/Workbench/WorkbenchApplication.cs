using System.Runtime.CompilerServices;

namespace VibeOCR.App.Workbench;

public sealed class WorkbenchApplication : IWorkbenchApplication
{
  private const int HistoryLimit = 256;
  private readonly object _gate = new();
  private readonly HashSet<string> _capabilities;
  private readonly List<WorkbenchStateEnvelope> _history = [];
  private readonly Dictionary<string, WorkbenchStateEnvelope> _snapshots =
    new(StringComparer.Ordinal);
  private readonly HashSet<WorkbenchStateMailbox> _subscriptions = [];
  private readonly IWorkbenchCommandHandler? _commandHandler;
  private readonly WorkbenchImageConversionOwner? _imageConversion;
  private WorkbenchRoute _route;
  private long _revision;
  private bool _disposed;
  private bool _initialStatesLoaded;

  public WorkbenchApplication(
    IEnumerable<string> capabilities,
    WorkbenchRoute initialRoute,
    IWorkbenchCommandHandler? commandHandler = null)
  {
    ArgumentNullException.ThrowIfNull(capabilities);
    _capabilities = capabilities.ToHashSet(StringComparer.Ordinal);
    _route = initialRoute;
    _commandHandler = commandHandler;
    _imageConversion = (commandHandler as DesktopWorkbenchCommandHandler)?.ImageConversion;
    _imageConversion?.SetRouteActive(initialRoute == WorkbenchRoute.ImageConversion);
    _snapshots["shell"] = ShellState(0);
    if (commandHandler is IWorkbenchStateSource stateSource)
    {
      stateSource.StateChanged += OnHandlerStateChanged;
    }
  }

  internal WorkbenchRoute CurrentRoute
  {
    get { lock (_gate) return _route; }
  }

  internal int ActiveSubscriptionCount
  {
    get { lock (_gate) return _subscriptions.Count; }
  }

  internal int PendingStateCount
  {
    get { lock (_gate) return _subscriptions.Sum(mailbox => mailbox.PendingCount); }
  }

  internal int MaximumPendingSubscriptionStates
  {
    get { lock (_gate) return _subscriptions.Count == 0 ? 0 : _subscriptions.Max(mailbox => mailbox.PendingCount); }
  }

  public async ValueTask<WorkbenchBootstrap> BootstrapAsync(
    CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    if (_commandHandler is IWorkbenchBootstrapSource bootstrapSource)
    {
      await bootstrapSource.PrepareBootstrapAsync(cancellationToken);
    }
    lock (_gate)
    {
      ObjectDisposedException.ThrowIf(_disposed, this);
      EnsureInitialStates();
      return new WorkbenchBootstrap(
        WorkbenchProtocol.Version,
        Guid.NewGuid(),
        _revision,
        _route,
        _snapshots.Values.OrderBy(state => state.Scope).ToArray(),
        _capabilities);
    }
  }

  public async ValueTask<WorkbenchCommandReceipt> ExecuteAsync(
    WorkbenchCommandEnvelope envelope,
    CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(envelope);
    cancellationToken.ThrowIfCancellationRequested();
    lock (_gate)
    {
      ObjectDisposedException.ThrowIf(_disposed, this);
      if (envelope.Command is NavigateWorkbenchCommand navigate)
      {
        if (_imageConversion is { } conversion && _route != navigate.Route)
        {
          if (navigate.Route == WorkbenchRoute.ImageConversion) conversion.SetRouteActive(true);
          else if (_route == WorkbenchRoute.ImageConversion)
          {
            conversion.SetRouteActive(false);
            OnHandlerStateChanged(conversion.CurrentState());
          }
        }
        _route = navigate.Route;
        _revision++;
        WorkbenchStateEnvelope state = ShellState(_revision);
        RecordAndPublish(state);
        return new WorkbenchCommandReceipt(
          envelope.Id,
          _revision,
          null);
      }
    }

    if (_commandHandler is null)
    {
      return Unsupported(envelope.Id);
    }

    WorkbenchCommandOutcome outcome = await _commandHandler.ExecuteAsync(
      envelope.Command,
      cancellationToken);
    lock (_gate)
    {
      ObjectDisposedException.ThrowIf(_disposed, this);
      if (outcome.Error is not null)
      {
        return new WorkbenchCommandReceipt(envelope.Id, _revision, outcome.Error);
      }
      foreach (WorkbenchState next in outcome.States)
      {
        // Owner 的异步结果可能在等待应用锁时退休；在发布点重读权威投影。
        WorkbenchState projected = next is ImageConversionWorkbenchState && _imageConversion is { } conversion
          ? conversion.CurrentState() : next;
        _revision++;
        RecordAndPublish(new WorkbenchStateEnvelope(
          _revision,
          projected.Scope,
          WorkbenchStateChange.Replace,
          projected));
      }
      return new WorkbenchCommandReceipt(envelope.Id, _revision, null);
    }
  }

  internal void RetireImageConversionDocument()
  {
    lock (_gate)
    {
      if (!_disposed && _imageConversion?.RetireDocument() is { } state)
        OnHandlerStateChanged(state);
    }
  }

  public async IAsyncEnumerable<WorkbenchStateEnvelope> SubscribeAsync(
    long afterRevision,
    [EnumeratorCancellation] CancellationToken cancellationToken,
    IReadOnlySet<string>? scopes = null)
  {
    scopes ??= WorkbenchStateMailbox.AllScopes;
    if (!scopes.IsSubsetOf(WorkbenchStateMailbox.AllScopes))
      throw new ArgumentException("Unknown workbench scope.", nameof(scopes));
    var mailbox = new WorkbenchStateMailbox(scopes);
    lock (_gate)
    {
      ObjectDisposedException.ThrowIf(_disposed, this);
      mailbox.Resync = _history.Count > 0 && afterRevision < _history[0].Revision - 1;
      foreach (WorkbenchStateEnvelope state in _history.Where(state => state.Revision > afterRevision))
        mailbox.Publish(state);
      if (mailbox.Resync) mailbox.Signal.Writer.TryWrite(true);
      _subscriptions.Add(mailbox);
    }

    try
    {
      await foreach (bool signal in mailbox.Signal.Reader.ReadAllAsync(cancellationToken))
      {
        WorkbenchStateEnvelope[] batch;
        lock (_gate) batch = mailbox.Drain(_snapshots.Values, _revision);
        foreach (WorkbenchStateEnvelope state in batch) yield return state;
      }
    }
    finally
    {
      lock (_gate)
      {
        _subscriptions.Remove(mailbox);
      }
    }
  }

  public async ValueTask DisposeAsync()
  {
    lock (_gate)
    {
      if (_disposed) return;
      _disposed = true;
      if (_commandHandler is IWorkbenchStateSource stateSource)
      {
        stateSource.StateChanged -= OnHandlerStateChanged;
      }
      foreach (WorkbenchStateMailbox mailbox in _subscriptions)
      {
        mailbox.Signal.Writer.TryComplete();
      }
      _subscriptions.Clear();
    }
    if (_commandHandler is IAsyncDisposable disposable)
    {
      await disposable.DisposeAsync();
    }
  }

  private WorkbenchStateEnvelope ShellState(long revision) => new(
    revision,
    "shell",
    WorkbenchStateChange.Replace,
    new ShellWorkbenchState(_route));

  private WorkbenchCommandReceipt Unsupported(Guid id) => new(
    id,
    _revision,
    new WorkbenchProblem(
      "unsupported_command",
      WorkbenchProblemCategory.InvalidCommand,
      false,
      "workbench.error.unsupportedCommand"));

  private void RecordAndPublish(WorkbenchStateEnvelope state)
  {
    if (!WorkbenchStateMailbox.AllScopes.Contains(state.Scope))
      throw new ArgumentException("Unknown workbench state scope.");
    _snapshots[state.Scope] = state;
    _history.Add(state);
    if (_history.Count > HistoryLimit) _history.RemoveAt(0);
    foreach (WorkbenchStateMailbox mailbox in _subscriptions)
    {
      mailbox.Publish(state);
    }
  }

  private void OnHandlerStateChanged(WorkbenchState state)
  {
    lock (_gate)
    {
      if (_disposed) return;
      _revision++;
      RecordAndPublish(new WorkbenchStateEnvelope(
        _revision,
        state.Scope,
        WorkbenchStateChange.Replace,
        state));
    }
  }

  private void EnsureInitialStates()
  {
    if (_initialStatesLoaded) return;
    if (_commandHandler is not IWorkbenchStateSource stateSource)
    {
      _initialStatesLoaded = true;
      return;
    }
    // 初始化是可重试事务：完整读取（可能抛出）与全部写入成功后才标记
    // 完成。旧实现先置位再读取，任何初始快照一次失败会让后续 bootstrap
    // 永久跳过初始化，只返回 shell 等少数快照——桥可用、命令可自行发布
    // 状态（二维码正常），但 about/update 永远缺失。
    IReadOnlyList<WorkbenchState> states = stateSource.InitialStates;
    foreach (WorkbenchState state in states)
    {
      _snapshots.TryAdd(
        state.Scope,
        new WorkbenchStateEnvelope(
          _revision,
          state.Scope,
          WorkbenchStateChange.Replace,
          state));
    }
    _initialStatesLoaded = true;
  }
}
