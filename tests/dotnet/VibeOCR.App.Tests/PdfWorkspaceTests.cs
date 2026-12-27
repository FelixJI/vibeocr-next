using System.Text.Json;
using VibeOCR.App.Features.Pdf;
using VibeOCR.App.ViewModels;
using VibeOCR.App.Web;
using VibeOCR.App.Workbench;
using VibeOCR.Platform.Bootstrap;
using VibeOCR.Platform.Inference;
using VibeOCR.Contracts.HttpV2;
using Wire = VibeOCR.Runtime.Contracts.Generated.Wire;
using Xunit;

namespace VibeOCR.App.Tests;

public sealed class PdfWorkspaceTests
{
  [Fact]
  public async Task SameNamedDocumentsRetainSelectionAndLateSaveAsOwnsOriginalEntry()
  {
    using var fixture = new Fixture();
    await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a", "same.pdf")), CancellationToken.None);
    PdfDocumentEntry first = Assert.Single(handler.PdfDocuments);
    await handler.ExecuteAsync(new PdfBoundCommand(first.Id, new SelectPdfPagesCommand((int[])[1])), CancellationToken.None);
    fixture.Client.PendingSave = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<WorkbenchCommandOutcome> save = handler.ExecuteAsync(new PdfBoundCommand(first.Id, new SavePdfAsCommand()), CancellationToken.None).AsTask();
    await fixture.Client.SaveEntered.Task;
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "b", "same.pdf")), CancellationToken.None);
    PdfDocumentEntry second = handler.PdfDocuments.Last();
    Assert.NotEqual(first.Id, second.Id); Assert.NotEqual(first.Model.SessionId, second.Model.SessionId);
    fixture.Client.PendingSave.SetResult(fixture.SaveTarget);
    await save;
    Assert.Equal(fixture.SaveTarget, first.Model.FilePath);
    Assert.EndsWith(Path.Combine("b", "same.pdf"), second.Model.FilePath!);
    Assert.True(second.Model.IsModified);
    var selected = await handler.ExecuteAsync(new PdfBoundCommand(first.Id, new ActivatePdfDocumentCommand()), CancellationToken.None);
    PdfWorkbenchState state = Assert.IsType<PdfWorkbenchState>(Assert.Single(selected.States));
    Assert.Equal(first.Id, state.DocumentId); Assert.Equal((int[])[1], state.SelectedPages!);
    await handler.ExecuteAsync(new PdfBoundCommand(first.Id, new SavePdfCommand()), CancellationToken.None);
    Assert.Equal(fixture.SaveTarget, fixture.Client.Saves.Last().Path);
  }

  [Fact]
  public async Task PendingSaveAsReservesTargetAgainstOpenAndAnotherSaveAs()
  {
    using var fixture = new Fixture(); await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    PdfDocumentEntry a = Assert.Single(handler.PdfDocuments);
    fixture.Client.PendingSave = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<WorkbenchCommandOutcome> save = handler.ExecuteAsync(new PdfBoundCommand(a.Id, new SavePdfAsCommand()), CancellationToken.None).AsTask();
    await fixture.Client.SaveEntered.Task;
    try
    {
      await handler.ExecuteAsync(new OpenDroppedPdfCommand(fixture.SaveTarget), CancellationToken.None);
      Assert.Single(handler.PdfDocuments); Assert.Equal(1, fixture.Client.Opens);
      await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "b.pdf")), CancellationToken.None);
      PdfDocumentEntry b = handler.PdfDocuments.Last();
      WorkbenchCommandOutcome conflict = await handler.ExecuteAsync(new PdfBoundCommand(b.Id, new SavePdfAsCommand()), CancellationToken.None);
      Assert.NotNull(conflict.Error); Assert.Single(fixture.Client.Saves);
      WorkbenchCommandOutcome sameEntry = await handler.ExecuteAsync(new PdfBoundCommand(a.Id, new ActivatePdfDocumentCommand()), CancellationToken.None);
      Assert.Null(sameEntry.Error);
      Assert.NotNull((await handler.ExecuteAsync(new PdfBoundCommand(a.Id, new SavePdfAsCommand()), CancellationToken.None)).Error);
      await handler.ExecuteAsync(new OpenDroppedPdfCommand(fixture.SaveTarget), CancellationToken.None);
      Assert.Equal(2, handler.PdfDocuments.Count); Assert.Equal(2, fixture.Client.Opens);
    }
    finally { fixture.Client.PendingSave.TrySetResult(fixture.SaveTarget); await save; }
    Assert.Equal(fixture.SaveTarget, a.Model.FilePath);
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(fixture.SaveTarget), CancellationToken.None);
    Assert.Equal(2, handler.PdfDocuments.Count); Assert.Equal(2, fixture.Client.Opens);
  }

  [Theory]
  [InlineData("failed")]
  [InlineData("cancelled")]
  [InlineData("unknown")]
  public async Task SaveAsTargetReleasesOnDefiniteFailureButUnconfirmedWaitsForClose(string disposition)
  {
    using var fixture = new Fixture(); await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    PdfDocumentEntry a = Assert.Single(handler.PdfDocuments);
    bool unknown = disposition == "unknown";
    using var cancel = new CancellationTokenSource();
    if (disposition == "cancelled") fixture.SavePicker = () => { cancel.Cancel(); return Task.FromResult<string?>(fixture.SaveTarget); };
    if (disposition != "cancelled") fixture.Client.SaveError = unknown ? new IOException("synthetic lost receipt")
      : new InferenceClientException(HttpV2ErrorCode.ValidationError, "synthetic rejected save", false);
    Assert.NotNull((await handler.ExecuteAsync(new PdfBoundCommand(a.Id, new SavePdfAsCommand()), cancel.Token)).Error);
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(fixture.SaveTarget), CancellationToken.None);
    Assert.Equal(unknown ? 1 : 2, handler.PdfDocuments.Count);
    Assert.True(a.Model.IsModified);
    if (unknown)
    {
      fixture.Decision = PdfCloseDecision.Discard;
      await handler.ExecuteAsync(new PdfBoundCommand(a.Id, new ClosePdfCommand()), CancellationToken.None);
      await handler.ExecuteAsync(new OpenDroppedPdfCommand(fixture.SaveTarget), CancellationToken.None);
      Assert.Single(handler.PdfDocuments); Assert.Equal(2, fixture.Client.Opens);
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task CloseSaveOnlyClosesAfterConfirmedSave(bool fail)
  {
    using var fixture = new Fixture(); await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    PdfDocumentEntry a = Assert.Single(handler.PdfDocuments); fixture.Decision = PdfCloseDecision.Save;
    if (fail) fixture.Client.SaveError = new InferenceClientException(HttpV2ErrorCode.ValidationError, "synthetic save rejection", false);
    bool closed = await handler.RequestCloseAllPdfAsync();
    Assert.Equal(!fail, closed); Assert.Single(fixture.Client.Saves);
    if (fail) { Assert.Single(handler.PdfDocuments); Assert.True(a.Model.IsModified); Assert.True(a.Model.HasSession); Assert.Empty(fixture.Client.Closed); }
    else { Assert.Empty(handler.PdfDocuments); Assert.False(a.Model.IsModified); Assert.Single(fixture.Client.Closed); }
  }

  [Fact]
  public async Task SameNamedSummariesRemainDistinctAfterAnotherDocumentCloses()
  {
    using var fixture = new Fixture(); await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "left", "same.pdf")), CancellationToken.None);
    PdfDocumentEntry a = Assert.Single(handler.PdfDocuments);
    var opened = await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "right", "same.pdf")), CancellationToken.None);
    PdfWorkbenchState before = Assert.IsType<PdfWorkbenchState>(Assert.Single(opened.States));
    Assert.Equal(2, before.Documents!.Select(item => item.Name).Distinct().Count());
    Assert.Contains("left", before.Documents![0].Name); Assert.Contains("right", before.Documents![1].Name);
    Assert.All(before.Documents!, item => Assert.DoesNotContain(fixture.Root, item.Name));
    string survivor = before.Documents![1].Name;
    fixture.Confirm = item => { Assert.Equal(before.Documents!.Single(document => document.DocumentId == item.Id).Name, item.DisplayName); return Task.FromResult(PdfCloseDecision.Discard); };
    await handler.ExecuteAsync(new PdfBoundCommand(a.Id, new ActivatePdfDocumentCommand()), CancellationToken.None);
    var closed = await handler.ExecuteAsync(new PdfBoundCommand(a.Id, new ClosePdfCommand()), CancellationToken.None);
    Assert.Equal(survivor, Assert.Single(Assert.IsType<PdfWorkbenchState>(Assert.Single(closed.States)).Documents!).Name);
  }

  [Theory]
  [InlineData("clean-cancel")]
  [InlineData("dirty-save")]
  [InlineData("discard-then-save")]
  [InlineData("discard-then-cancel")]
  [InlineData("unchanged-clean")]
  public async Task CloseDistinguishesChangedDraftFromOriginalAndNeverSavesItImplicitly(string mode)
  {
    using var fixture = new Fixture(); await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    PdfDocumentEntry entry = Assert.Single(handler.PdfDocuments);
    if (mode is "clean-cancel" or "unchanged-clean") await entry.Model.SaveAsync(entry.Model.FilePath!, CancellationToken.None);
    int saved = fixture.Client.Saves.Count, confirmations = 0;
    entry.Preview = JsonSerializer.Deserialize<PdfPreviewPosition>(JsonSerializer.Serialize(new {block=2, page=0, revision=entry.Model.Revision, originalText="原文", draft=mode == "unchanged-clean" ? "原文" : "真实新草稿 R4TAIL"}), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    fixture.Confirm = _ => { confirmations++; return Task.FromResult(mode == "dirty-save" ? PdfCloseDecision.Save : mode is "discard-then-save" or "discard-then-cancel" ? confirmations == 1 ? PdfCloseDecision.Discard : mode == "discard-then-save" ? PdfCloseDecision.Save : PdfCloseDecision.Cancel : PdfCloseDecision.Cancel); };
    bool closed = await handler.RequestCloseAllPdfAsync();
    if (mode is "clean-cancel" or "dirty-save" or "discard-then-cancel") { Assert.False(closed); Assert.Single(handler.PdfDocuments); Assert.Empty(fixture.Client.Closed); Assert.Equal(saved, fixture.Client.Saves.Count); Assert.Equal(mode == "discard-then-cancel" ? 2 : 1, confirmations); Assert.Equal("真实新草稿 R4TAIL", entry.Preview.Draft); }
    else { Assert.True(closed); Assert.Single(fixture.Client.Closed); Assert.Equal(mode == "discard-then-save" ? 2 : 0, confirmations); Assert.Equal(saved + (mode == "discard-then-save" ? 1 : 0), fixture.Client.Saves.Count); }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task CloseAndExitFlushLatestDraftInsideNarrowGateAndCancelRemainsUsable(bool exit)
  {
    using var fixture = new Fixture(); await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    PdfDocumentEntry entry = Assert.Single(handler.PdfDocuments);
    await entry.Model.SaveAsync(entry.Model.FilePath!, CancellationToken.None);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int confirmations = 0;
    fixture.Confirm = item => { confirmations++; Assert.True(item.HasUnsubmittedDraft); return Task.FromResult(PdfCloseDecision.Cancel); };
    fixture.PreviewFlush = async id => {
      Assert.Equal(entry.Id, id); entered.TrySetResult(); await release.Task;
      var commit = await handler.ExecuteAsync(new PdfBoundCommand(id, new SetPdfPreviewPositionCommand(new PdfPreviewPosition(Block: 2, Draft: "最后击键 R4TAIL", OriginalText: "原文", Revision: entry.Model.Revision, Page: 0))), CancellationToken.None);
      Assert.Null(commit.Error); return true;
    };
    Task<bool> closing = exit ? handler.RequestCloseAllPdfAsync() : CloseOne();
    async Task<bool> CloseOne() { await handler.ExecuteAsync(new PdfBoundCommand(entry.Id, new ClosePdfCommand()), CancellationToken.None); return handler.PdfDocuments.Count == 0; }
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    try
    {
      Assert.NotNull((await handler.ExecuteAsync(new PdfBoundCommand(entry.Id, new RotatePdfCommand(90, "all")), CancellationToken.None)).Error);
      Assert.NotNull((await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "b.pdf")), CancellationToken.None)).Error);
    }
    finally { release.TrySetResult(); }
    Assert.False(await closing); Assert.Equal(1, confirmations); Assert.Empty(fixture.Client.Closed);
    Assert.Equal("最后击键 R4TAIL", entry.Preview.Draft); Assert.False(entry.Closing);
    fixture.PreviewFlush = _ => Task.FromResult(false);
    Assert.False(await handler.RequestCloseAllPdfAsync()); Assert.Equal(1, confirmations); Assert.Single(handler.PdfDocuments);
    // 临时排空门已关闭，取消退出后仍可正常使用工作区。
    fixture.PreviewFlush = _ => Task.FromResult(true);
    Assert.Null((await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "b.pdf")), CancellationToken.None)).Error);
    Assert.Equal(2, handler.PdfDocuments.Count);
  }

  [Fact]
  public async Task CloseAllFlushesOnlyOriginallyActiveDocumentLast()
  {
    using var fixture = new Fixture();
    await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "b.pdf")), CancellationToken.None);
    PdfDocumentEntry a = handler.PdfDocuments[0];
    PdfDocumentEntry b = handler.PdfDocuments[1];
    string aSession = a.Model.SessionId!, bSession = b.Model.SessionId!;
    // Documents=[A,B] 且重新激活队首 A；Web 投影是异步的，flush 模拟只有当前 A 就绪，
    // 对提升后尚未投影的 B 立即 flush 会 false。
    await handler.ExecuteAsync(new PdfBoundCommand(a.Id, new ActivatePdfDocumentCommand()), CancellationToken.None);
    a.Preview = JsonSerializer.Deserialize<PdfPreviewPosition>(JsonSerializer.Serialize(
        new { block = 2, page = 0, revision = a.Model.Revision, originalText = "原文", draft = "队首活动草稿" }),
        new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    var flushed = new List<string>();
    fixture.PreviewFlush = id => { flushed.Add(id); return Task.FromResult(id == a.Id); };
    int confirmations = 0;
    fixture.Confirm = _ => { confirmations++; return Task.FromResult(PdfCloseDecision.Discard); };

    bool closed = await handler.RequestCloseAllPdfAsync();

    Assert.True(closed);
    // 非活动 B 先关、原活动 A 最后关；flush 只作用于仍被投影的 A。
    Assert.Equal(new[] { bSession, aSession }, fixture.Client.Closed);
    Assert.Equal(new[] { a.Id }, flushed);
    Assert.Empty(handler.PdfDocuments);
    // 活动草稿按既有规则保护：仅在关闭真正成功后随 Discard 决定丢弃；Discard 不隐式保存。
    Assert.Equal(3, confirmations);
    Assert.Equal("", a.Preview.Draft);
    Assert.Empty(fixture.Client.Saves);
  }

  [Fact]
  public async Task OpenAwaitingPreviewCannotSwitchDuringLaterCloseConfirmation()
  {
    using var fixture = new Fixture(); await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    PdfDocumentEntry entry = Assert.Single(handler.PdfDocuments);
    var firstDrain = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    int drains = 0;
    fixture.PreviewFlush = _ => ++drains == 1 ? firstDrain.Task : Task.FromResult(true);
    var confirming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var decision = new TaskCompletionSource<PdfCloseDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Confirm = _ => { confirming.TrySetResult(); return decision.Task; };
    Task<WorkbenchCommandOutcome> opening = handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "b.pdf")), CancellationToken.None).AsTask();
    Task<WorkbenchCommandOutcome> closing = handler.ExecuteAsync(new PdfBoundCommand(entry.Id, new ClosePdfCommand()), CancellationToken.None).AsTask();
    try
    {
      await confirming.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      firstDrain.TrySetResult(true);
      Assert.NotNull((await opening).Error); Assert.Single(handler.PdfDocuments); Assert.Equal(1, fixture.Client.Opens);
    }
    finally { firstDrain.TrySetResult(true); decision.TrySetResult(PdfCloseDecision.Cancel); await opening; await closing; }
    Assert.False(entry.Closing); Assert.Empty(fixture.Client.Closed);
  }

  [Fact]
  public async Task WindowAndSwitchRevokePublishedResourcesAndDuplicateTargetActivates()
  {
    using var fixture = new Fixture(70);
    await using var handler = fixture.Handler();
    string path = Path.Combine(fixture.Root, "a.pdf");
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(path), CancellationToken.None);
    PdfDocumentEntry first = Assert.Single(handler.PdfDocuments);
    var initial = await handler.ExecuteAsync(new PdfBoundCommand(first.Id, new SetPdfWindowCommand(0)), CancellationToken.None);
    string url = Assert.IsType<PdfWorkbenchState>(Assert.Single(initial.States)).Pages![0].Thumbnail!.Url;
    Assert.Equal(64, Directory.GetFiles(fixture.Root, "*.png", SearchOption.AllDirectories).Length);
    await handler.ExecuteAsync(new PdfBoundCommand(first.Id, new SetPdfWindowCommand(64)), CancellationToken.None);
    Assert.Equal(6, Directory.GetFiles(fixture.Root, "*.png", SearchOption.AllDirectories).Length);
    Assert.Throws<WorkbenchResourceAccessException>(() => fixture.Broker.OpenAsync(new Uri(url), TestContext.Current.CancellationToken).GetAwaiter().GetResult());
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "b.pdf")), CancellationToken.None);
    Assert.Equal(64, Directory.GetFiles(fixture.Root, "*.png", SearchOption.AllDirectories).Length);
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(path), CancellationToken.None);
    Assert.Equal(2, handler.PdfDocuments.Count);
    Assert.Equal(6, Directory.GetFiles(fixture.Root, "*.png", SearchOption.AllDirectories).Length);
  }

  [Theory]
  [InlineData("return-zero")]
  [InlineData("same-window")]
  [InlineData("aba")]
  public async Task LateWindowRenderCannotAdoptOutdatedOrDuplicateResources(string mode)
  {
    using var fixture = new Fixture(70); await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    PdfDocumentEntry entry = Assert.Single(handler.PdfDocuments);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var deferred = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    int calls = 0;
    fixture.Client.RenderPage = page => {
      if (page == 64 && Interlocked.Increment(ref calls) == 1) { entered.TrySetResult(); return deferred.Task; }
      return Task.FromResult(new byte[] { 4, 5, 6 });
    };
    Task<WorkbenchCommandOutcome> late = handler.ExecuteAsync(new PdfBoundCommand(entry.Id, new SetPdfWindowCommand(64)), CancellationToken.None).AsTask();
    await entered.Task;
    PdfWorkbenchState current;
    try
    {
      if (mode != "same-window") await handler.ExecuteAsync(new PdfBoundCommand(entry.Id, new SetPdfWindowCommand(0)), CancellationToken.None);
      WorkbenchCommand refresh = mode == "same-window" ? new SelectPdfPagesCommand((int[])[0]) : new SetPdfWindowCommand(mode == "return-zero" ? 0 : 64);
      var outcome = await handler.ExecuteAsync(new PdfBoundCommand(entry.Id, refresh), CancellationToken.None);
      current = Assert.IsType<PdfWorkbenchState>(Assert.Single(outcome.States));
      Assert.Null(outcome.Error);
    }
    finally { deferred.TrySetResult([1, 2, 3]); await late; }
    Assert.Equal(mode == "return-zero" ? 64 : 6, Directory.GetFiles(fixture.Root, "*.png", SearchOption.AllDirectories).Length);
    Assert.All(current.Pages!, page => Assert.NotNull(page.Thumbnail));
    await using var published = await fixture.Broker.OpenAsync(new Uri(current.Pages![0].Thumbnail!.Url), CancellationToken.None);
    Assert.Equal(mode == "return-zero" ? 0 : 64, current.WindowStart);
  }

  [Theory]
  [InlineData("cancel")]
  [InlineData("change-selection")]
  [InlineData("switch-document")]
  public async Task PageCopyFolderChoiceCannotSwitchToAnotherSelectionOrDocument(string action)
  {
    using var fixture = new Fixture(4);
    var pick = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    int pickers = 0;
    await using var handler = fixture.Handler(() => { pickers++; return pick.Task; });
    var ct = TestContext.Current.CancellationToken;
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "source.pdf")), ct);
    var first = Assert.Single(handler.PdfDocuments);
    first.Model.SetInspectionCapabilities((string[])["pdf.copy-export.v1", "pdf.page-copy.v1"]);
    int[] pages = [0, 2];
    await handler.ExecuteAsync(new SelectPdfPagesCommand(pages), ct);
    var request = new PdfBoundCommand(first.Id, new ExportPdfPagesCommand(pages), first.Model.Revision);
    Assert.NotNull((await handler.ExecuteAsync(request with { Revision = first.Model.Revision + 1 }, ct)).Error);
    Assert.Equal(0, pickers);
    var original = handler.ExecuteAsync(request, ct).AsTask();
    try
    {
      Assert.Equal(1, pickers);
      Assert.NotNull((await handler.ExecuteAsync(request, ct)).Error);
      Assert.NotNull((await handler.ExecuteAsync(new ExportPdfDocumentsCommand(false, false), ct)).Error);
      Assert.Equal(1, pickers);
      if (action == "change-selection")
        Assert.Null((await handler.ExecuteAsync(new SelectPdfPagesCommand((int[])[0, 1]), ct)).Error);
      if (action == "switch-document")
        Assert.Null((await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "other.pdf")), ct)).Error);
      pick.SetResult(action == "cancel" ? null : fixture.Root);
      var outcome = await original.WaitAsync(TimeSpan.FromSeconds(5), ct);
      if (action == "cancel")
      {
        Assert.Null(outcome.Error);
        Assert.Contains("已取消", first.PageCopyNotice);
      }
      else
      {
        Assert.NotNull(outcome.Error);
        Assert.All(handler.PdfDocuments, entry => Assert.Null(entry.PageCopyNotice));
      }
      Assert.Empty(fixture.Client.PageCopies);
      Assert.Empty(fixture.Client.Saves);
    }
    finally { pick.TrySetResult(null); }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task PageCopyCancellingANewFolderNeverReportsAnotherSuccess(bool lost)
  {
    using var fixture = new Fixture(4);
    var ct = TestContext.Current.CancellationToken;
    int picked = 0;
    await using var handler = fixture.Handler(() => Task.FromResult(++picked == 1 ? fixture.Root : null));
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "source.pdf")), ct);
    var entry = Assert.Single(handler.PdfDocuments);
    entry.Model.SetInspectionCapabilities((string[])["pdf.copy-export.v1", "pdf.page-copy.v1"]);
    if (lost) fixture.Client.SaveError = new IOException("lost after submit");
    int[] pages = [0, 2];
    await handler.ExecuteAsync(new SelectPdfPagesCommand(pages), ct);
    var request = new PdfBoundCommand(entry.Id, new ExportPdfPagesCommand(pages), entry.Model.Revision);
    var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    handler.StateChanged += state =>
    {
      if (state is PdfWorkbenchState { IsBusy: false, ExportingPages: false, PageCopyNotice: { } notice })
        first.TrySetResult(notice);
    };
    Assert.Null((await handler.ExecuteAsync(request, ct)).Error);
    Assert.Contains(lost ? "结果未确认" : "已导出 2 页", await first.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));

    var cancelled = await handler.ExecuteAsync(request, ct);
    Assert.Null(cancelled.Error);
    var shown = Assert.IsType<PdfWorkbenchState>(Assert.Single(cancelled.States));
    Assert.Contains("已取消", shown.PageCopyNotice);
    Assert.DoesNotContain("已导出", shown.PageCopyNotice);
    Assert.DoesNotContain("已导出", shown.Summary);
    if (lost)
    {
      Assert.Contains("source_选页.pdf", shown.PageCopyNotice);
      Assert.Equal("pdf.pageCopyUnconfirmed", shown.StatusCode);
    }
    Assert.Equal(shown.PageCopyNotice, entry.PageCopyNotice);
    Assert.Single(fixture.Client.PageCopies);
    Assert.Empty(fixture.Client.Saves);
  }

  [Theory]
  [InlineData("recovery")]
  [InlineData("rejected")]
  [InlineData("lost")]
  public async Task PageCopyCancelDuringCommitShowsOnlyFinalOutcomeWithoutPrivateDirectory(string outcome)
  {
    using var fixture = new Fixture(4);
    var ct = TestContext.Current.CancellationToken;
    await using var handler = fixture.Handler(() => Task.FromResult<string?>(fixture.Root));
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "source.pdf")), ct);
    var entry = Assert.Single(handler.PdfDocuments);
    entry.Model.SetInspectionCapabilities((string[])["pdf.copy-export.v1", "pdf.page-copy.v1"]);
    int[] pages = [0, 2];
    await handler.ExecuteAsync(new SelectPdfPagesCommand(pages), ct);
    string target = Path.Combine(fixture.Root, "source_选页.pdf");
    fixture.Client.PendingSave = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var recovery = new InferenceClientException(HttpV2ErrorCode.InternalError, "pending save", false,
      new Dictionary<string, JsonElement>
      {
        ["reason_code"] = JsonSerializer.SerializeToElement("pdf_save_outcome"),
        ["committed"] = JsonSerializer.SerializeToElement(false),
        ["session_usable"] = JsonSerializer.SerializeToElement(true),
        ["path"] = JsonSerializer.SerializeToElement(target),
        ["recovery_path"] = JsonSerializer.SerializeToElement(target + ".vibeocr-incremental"),
      });
    var done = new TaskCompletionSource<PdfWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    handler.StateChanged += state =>
    {
      if (state is PdfWorkbenchState { IsBusy: false, ExportingPages: false, PageCopyNotice: not null } pdf)
        done.TrySetResult(pdf);
    };
    var request = new PdfBoundCommand(entry.Id, new ExportPdfPagesCommand(pages), entry.Model.Revision);
    Assert.Null((await handler.ExecuteAsync(request, ct)).Error);
    try
    {
      await fixture.Client.SaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      var cancel = await handler.ExecuteAsync(new PdfBoundCommand(entry.Id, new CancelPdfCommand()), ct);
      var waiting = Assert.IsType<PdfWorkbenchState>(Assert.Single(cancel.States));
      Assert.True(waiting.ExportingPages);
      Assert.Contains("等待实际结果", waiting.Summary);
    }
    finally
    {
      Exception error = outcome switch
      {
        "lost" => new IOException("lost receipt"),
        "rejected" => new InferenceClientException(HttpV2ErrorCode.ValidationError, "target already exists", false),
        _ => recovery,
      };
      fixture.Client.PendingSave.SetException(error);
    }
    var shown = await done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    string json = WorkbenchBridgeCodec.SerializeState(Guid.NewGuid(),
      new WorkbenchStateEnvelope(1, "pdf", WorkbenchStateChange.Replace, shown));
    Assert.Equal(target, Assert.Single(fixture.Client.PageCopies).Path);
    Assert.DoesNotContain("等待", shown.Summary);
    Assert.Equal(outcome == "lost" ? "pdf.pageCopyUnconfirmed" : "pdf.failed", shown.StatusCode);
    if (outcome == "recovery")
    {
      Assert.Contains("未提交", shown.PageCopyNotice);
      Assert.Contains("恢复", shown.Summary);
    }
    else if (outcome == "lost") Assert.Contains("请先核对输出目录中的 source_选页.pdf", shown.PageCopyNotice);
    else Assert.DoesNotContain("结果未确认", shown.PageCopyNotice);
    Assert.DoesNotContain(Path.GetFileName(fixture.Root), json);
    Assert.DoesNotContain(".vibeocr-incremental", json);
  }

  [Fact]
  public async Task PageCopyReservesItsOwnNameAndLeavesBatchRetryAndBothDocumentsAlone()
  {
    using var fixture = new Fixture(129);
    var workspace = new PdfWorkspace();
    var other = workspace.Add(Model(fixture.Client));
    await other.Model.OpenPathAsync(Path.Combine(fixture.Root, "other.pdf"), CancellationToken.None);
    var entry = workspace.Add(Model(fixture.Client));
    string source = Path.Combine(fixture.Root, "manual.pdf");
    await entry.Model.OpenPathAsync(source, CancellationToken.None);
    entry.Model.SetInspectionCapabilities((string[])["pdf.copy-export.v1", "pdf.page-copy.v1"]);
    entry.SelectedPages.UnionWith((int[])[0, 2, 128]);
    fixture.Client.FailCopy = other.Model.SessionId;
    await workspace.ExportAsync(fixture.Root, false, false, () => { }, CancellationToken.None);
    var previous = workspace.ExportItems.ToArray();
    fixture.Client.Saves.Clear();

    workspace.ReserveSaveAsTarget(other, Path.Combine(fixture.Root, "manual_选页.pdf"));
    var plan = workspace.CreatePageCopyPlan(entry, (int[])[128, 0, 2]);
    // 等待选目录时调整的设置不改变已确认的导出计划。
    entry.Model.SetProcessingSettings(entry.Model.ProcessingSettings with { CompressOnSave = false });
    PdfSaveResult result = await workspace.ExportPagesAsync(fixture.Root, plan, CancellationToken.None);

    Assert.Equal(PdfSaveDisposition.Saved, result.Disposition);
    var sent = Assert.Single(fixture.Client.PageCopies);
    Assert.Equal(entry.Model.SessionId, sent.Session);
    Assert.Equal((int[])[0, 2, 128], sent.Pages);
    Assert.True(sent.Compress);
    Assert.Equal(Path.Combine(fixture.Root, "manual_选页_1.pdf"), sent.Path);
    Assert.Contains("已导出 3 页到 manual_选页_1.pdf", entry.PageCopyNotice);
    Assert.DoesNotContain(fixture.Root, entry.PageCopyNotice);
    Assert.Empty(fixture.Client.Saves);
    Assert.False(workspace.ExportingPages);
    Assert.Equal(previous, workspace.ExportItems);
    Assert.Equal(other.Id, Assert.Single(workspace.CreateExportPlan(false, true)).DocumentId);
    Assert.Equal(source, entry.Model.FilePath);
    Assert.All(workspace.Documents, document => Assert.True(document.Model.IsModified));
    Assert.True(entry.SelectedPages.SetEquals((int[])[0, 2, 128]));
  }

  [Fact]
  public async Task PageCopyRequiresCapabilityAndTheSameActiveDocumentAndSelection()
  {
    using var fixture = new Fixture(4);
    var workspace = new PdfWorkspace();
    var entry = workspace.Add(Model(fixture.Client));
    await entry.Model.OpenPathAsync(Path.Combine(fixture.Root, "a.pdf"), CancellationToken.None);
    entry.SelectedPages.UnionWith((int[])[0, 2]);
    Assert.Throws<InvalidOperationException>(() => workspace.CreatePageCopyPlan(entry, (int[])[0, 2]));
    entry.Model.SetInspectionCapabilities((string[])["pdf.copy-export.v1", "pdf.page-copy.v1"]);
    Assert.Throws<InvalidOperationException>(() => workspace.CreatePageCopyPlan(entry, (int[])[]));
    Assert.Throws<InvalidOperationException>(() => workspace.CreatePageCopyPlan(entry, (int[])[0, 1]));
    var plan = workspace.CreatePageCopyPlan(entry, (int[])[0, 2]);
    var other = workspace.Add(Model(fixture.Client));
    await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.ExportPagesAsync(fixture.Root, plan, CancellationToken.None));
    workspace.Activate(entry);
    entry.SelectedPages.Remove(2);
    await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.ExportPagesAsync(fixture.Root, plan, CancellationToken.None));
    entry.SelectedPages.Add(2);
    await entry.Model.RotateAsync((int[])[0], 90, CancellationToken.None);
    await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.ExportPagesAsync(fixture.Root, plan, CancellationToken.None));
    Assert.Empty(fixture.Client.PageCopies);
    Assert.Empty(fixture.Client.Saves);
    Assert.Null(other.PageCopyNotice);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task PageCopyDistinguishesLostReceiptFromRefusalAndNeverRetriesAsWholeDocument(bool lost)
  {
    using var fixture = new Fixture(4);
    var workspace = new PdfWorkspace();
    var entry = workspace.Add(Model(fixture.Client));
    string source = Path.Combine(fixture.Root, "source.pdf");
    await entry.Model.OpenPathAsync(source, CancellationToken.None);
    entry.Model.SetInspectionCapabilities((string[])["pdf.copy-export.v1", "pdf.page-copy.v1"]);
    entry.SelectedPages.Add(1);
    var plan = workspace.CreatePageCopyPlan(entry, (int[])[1]);
    Assert.Equal(PdfSaveDisposition.Saved, (await workspace.ExportPagesAsync(fixture.Root, plan, CancellationToken.None)).Disposition);
    fixture.Client.SaveError = lost ? new IOException("lost after submit") :
      new InferenceClientException(HttpV2ErrorCode.ValidationError, "target already exists", false);
    var result = await workspace.ExportPagesAsync(fixture.Root, plan, CancellationToken.None);
    Assert.Equal(lost ? PdfSaveDisposition.Unconfirmed : PdfSaveDisposition.Failed, result.Disposition);
    Assert.DoesNotContain("已导出", entry.Model.Summary);
    if (lost) Assert.Contains("请先核对输出目录中的 source_选页.pdf", entry.PageCopyNotice);
    else Assert.DoesNotContain("结果未确认", entry.PageCopyNotice);
    Assert.False(entry.Model.IsSettling);
    Assert.True(entry.Model.IsModified);
    Assert.Equal(source, entry.Model.FilePath);
    Assert.Empty(workspace.CreateExportPlan(false, true));
    Assert.Empty(fixture.Client.Saves);
    Assert.Equal(2, fixture.Client.PageCopies.Count);
  }

  [Fact]
  public async Task CopyBatchRecordsPartialFailureRetryAndCancellationWithoutClearingDirty()
  {
    var client = new Client(); var workspace = new PdfWorkspace();
    for (int i = 0; i < 3; i++)
    { var model = Model(client); await model.OpenPathAsync(Path.Combine(Path.GetTempPath(), $"batch-{i}.pdf"), CancellationToken.None); workspace.Add(model); }
    string directory = Path.Combine(Path.GetTempPath(), $"t4-export-{Guid.NewGuid():N}"); Directory.CreateDirectory(directory);
    client.FailCopy = workspace.Documents[1].Model.SessionId;
    await workspace.ExportAsync(directory, false, false, () => { }, CancellationToken.None);
    Assert.Equal((string[])["saved", "failed", "saved"], workspace.ExportItems.Select(item => item.Status));
    Assert.All(workspace.Documents, entry => Assert.True(entry.Model.IsModified));
    client.FailCopy = null;
    await workspace.ExportAsync(directory, false, true, () => { }, CancellationToken.None);
    Assert.All(workspace.ExportItems, item => Assert.Equal("saved", item.Status));
    client.PendingSave = new(TaskCreationOptions.RunContinuationsAsynchronously);
    client.SaveEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task exporting = workspace.ExportAsync(directory, false, false, () => { }, CancellationToken.None);
    await client.SaveEntered.Task;
    workspace.CancelExport(); client.PendingSave.SetResult(client.Saves.Last().Path);
    await exporting;
    Assert.Equal((string[])["saved", "cancelled", "not_started"], workspace.ExportItems.Select(item => item.Status));
    Assert.All(workspace.Documents, entry => Assert.True(entry.Model.IsModified));
  }

  [Fact]
  public async Task ExportAfterSaveGateSuspendsAfterRealResultAndBeforeTerminalAssignment()
  {
    var client = new Client(); var workspace = new PdfWorkspace();
    for (int i = 0; i < 2; i++)
    { var model = Model(client); await model.OpenPathAsync(Path.Combine(Path.GetTempPath(), $"gate-{i}.pdf"), CancellationToken.None); workspace.Add(model); }
    string directory = Path.Combine(Path.GetTempPath(), $"t4-gate-{Guid.NewGuid():N}"); Directory.CreateDirectory(directory);
    client.PendingSave = new(TaskCreationOptions.RunContinuationsAsynchronously);
    var gated = new TaskCompletionSource<PdfSaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Task exporting = workspace.ExportAsync(directory, false, false, () => { }, CancellationToken.None,
      afterSave: result => { gated.TrySetResult(result); return release.Task; });
    await client.SaveEntered.Task;
    // 真实保存请求在途：第一项 saving、第二项未开始。
    Assert.Equal((string[])["saving", "not_started"], workspace.ExportItems.Select(item => item.Status));
    client.PendingSave.SetResult(client.Saves.Last().Path);
    PdfSaveResult first = await gated.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    Assert.Equal(PdfSaveDisposition.Saved, first.Disposition);
    // gate 在真实保存结果之后、终态落账之前：仍是 saving，第二项不推进。
    Assert.Equal((string[])["saving", "not_started"], workspace.ExportItems.Select(item => item.Status));
    workspace.CancelExport();
    release.TrySetResult();
    await exporting;
    Assert.Equal((string[])["saved", "cancelled"], workspace.ExportItems.Select(item => item.Status));
    Assert.All(workspace.Documents, entry => Assert.True(entry.Model.IsModified));
  }

  [Fact]
  public async Task OwnerSmokeProbeWitnessesPublicCancelAndIgnoresStaleOrCloseFlowCancel()
  {
    using var fixture = new Fixture();
    string directory = Path.Combine(fixture.Root, "exports"); Directory.CreateDirectory(directory);
    await using var handler = fixture.Handler(() => Task.FromResult<string?>(directory));
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "b.pdf")), CancellationToken.None);
    PdfDocumentEntry first = handler.PdfDocuments[0];
    long generation = Assert.IsType<PdfWorkbenchState>(Assert.Single((await handler.ExecuteAsync(new PdfBoundCommand(first.Id, new ActivatePdfDocumentCommand()), CancellationToken.None)).States)).ExportGeneration;
    var probe = new WorkbenchPdfOwner.PdfExportCancelSmokeProbe(directory, generation + 1);
    handler.Pdf.ExportSmokeProbe = probe;
    var published = new List<PdfWorkbenchState>();
    void OnStateChanged(WorkbenchState state) { if (state is PdfWorkbenchState pdf) lock (published) published.Add(pdf); }
    handler.StateChanged += OnStateChanged;
    try
    {
      fixture.Client.PendingSave = new(TaskCreationOptions.RunContinuationsAsynchronously);
      fixture.Client.SaveEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
      await handler.ExecuteAsync(new ExportPdfDocumentsCommand(false, false), CancellationToken.None);
      await fixture.Client.SaveEntered.Task;
      fixture.Client.PendingSave.SetResult(fixture.Client.Saves.Last().Path);
      PdfSaveResult firstSave = await probe.FirstSave.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      Assert.Equal(PdfSaveDisposition.Saved, firstSave.Disposition);
      Assert.True(probe.GateAttached); Assert.Null(probe.GateFault);
      // gate 挂起中已发布的权威状态：第一份 saving、第二份未开始。
      PdfWorkbenchState gatedState;
      lock (published) gatedState = published.Last(state => state.Exporting);
      Assert.Equal((string[])["saving", "not_started"], gatedState.ExportItems!.Select(item => item.Status));
      // 公共停止按钮驱动的取消命令：回执后才放行，终态保留一份 saved + 一项 cancelled。
      await handler.ExecuteAsync(new CancelPdfExportCommand(), CancellationToken.None);
      await probe.PublicCancelApplied.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
      probe.Release.TrySetResult();
      PdfWorkbenchState final;
      using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(10));
      while (true)
      {
        final = Assert.IsType<PdfWorkbenchState>(Assert.Single((await handler.ExecuteAsync(new PdfBoundCommand(first.Id, new ActivatePdfDocumentCommand()), CancellationToken.None)).States));
        if (!final.Exporting && final.ExportItems is { Count: 2 } && final.ExportItems.All(item => item.Status != "saving")) break;
        await Task.Delay(50, bounded.Token);
      }
      Assert.Equal((string[])["saved", "cancelled"], final.ExportItems!.Select(item => item.Status));
      Assert.All(handler.PdfDocuments, entry => Assert.True(entry.Model.IsModified));
    }
    finally
    {
      probe.Release.TrySetResult(); handler.Pdf.ExportSmokeProbe = null; handler.StateChanged -= OnStateChanged;
    }
    // 陈旧 generation 与关闭流程（同样调用 Workspace.CancelExport）都不得伪造公共取消回执。
    var stale = new WorkbenchPdfOwner.PdfExportCancelSmokeProbe(directory, generation + 5);
    handler.Pdf.ExportSmokeProbe = stale;
    try
    {
      await handler.ExecuteAsync(new CancelPdfExportCommand(), CancellationToken.None);
      fixture.Decision = PdfCloseDecision.Discard;
      await handler.RequestCloseAllPdfAsync();
      Assert.False(stale.PublicCancelApplied.Task.IsCompleted);
      Assert.False(stale.FirstSave.Task.IsCompleted);
      Assert.False(stale.GateAttached); Assert.Null(stale.GateFault);
    }
    finally { handler.Pdf.ExportSmokeProbe = null; }
  }

  [Fact]
  public async Task OwnerSmokeProbeRequiresExactDirectoryAndUnreleasedGateFailsWitnessWithoutHanging()
  {
    using var fixture = new Fixture();
    string directory = Path.Combine(fixture.Root, "exports"); Directory.CreateDirectory(directory);
    await using var handler = fixture.Handler(() => Task.FromResult<string?>(directory));
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "b.pdf")), CancellationToken.None);
    async Task<PdfWorkbenchState> ActivateAsync()
      => Assert.IsType<PdfWorkbenchState>(Assert.Single((await handler.ExecuteAsync(new PdfBoundCommand(handler.PdfDocuments[0].Id, new ActivatePdfDocumentCommand()), CancellationToken.None)).States));
    async Task<PdfWorkbenchState> WaitForExportSettledAsync()
    {
      using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(10));
      while (true)
      {
        PdfWorkbenchState state = await ActivateAsync();
        if (!state.Exporting && state.ExportItems is { Count: 2 } && state.ExportItems.All(item => item.Status != "saving")) return state;
        await Task.Delay(50, bounded.Token);
      }
    }
    // generation 匹配但目录不匹配：探针不接入 gate，也不获得任何信号。
    var mismatched = new WorkbenchPdfOwner.PdfExportCancelSmokeProbe(Path.Combine(fixture.Root, "elsewhere"), (await ActivateAsync()).ExportGeneration + 1);
    handler.Pdf.ExportSmokeProbe = mismatched;
    try
    {
      Assert.Null((await handler.ExecuteAsync(new ExportPdfDocumentsCommand(false, false), CancellationToken.None)).Error);
      Assert.All((await WaitForExportSettledAsync()).ExportItems!, item => Assert.Equal("saved", item.Status));
      Assert.False(mismatched.GateAttached); Assert.False(mismatched.FirstSave.Task.IsCompleted); Assert.Null(mismatched.GateFault);
    }
    finally { handler.Pdf.ExportSmokeProbe = null; }
    // 目录匹配但从未释放：兑底超时放行真实队列（不挂死），同时显式记录故障使见证必败。
    var probe = new WorkbenchPdfOwner.PdfExportCancelSmokeProbe(directory, (await ActivateAsync()).ExportGeneration + 1) { GateTimeout = TimeSpan.FromMilliseconds(100) };
    handler.Pdf.ExportSmokeProbe = probe;
    try
    {
      Assert.Null((await handler.ExecuteAsync(new ExportPdfDocumentsCommand(false, false), CancellationToken.None)).Error);
      Assert.All((await WaitForExportSettledAsync()).ExportItems!, item => Assert.Equal("saved", item.Status));
      Assert.True(probe.GateAttached); Assert.True(probe.FirstSave.Task.IsCompleted);
      Assert.IsType<TimeoutException>(probe.GateFault);
      Assert.False(probe.Release.Task.IsCompleted);
    }
    finally { probe.Release.TrySetResult(); handler.Pdf.ExportSmokeProbe = null; }
  }

  [Fact]
  public async Task IdleOrdinaryCloseNeverPublishesCancelled()
  {
    using var fixture = new Fixture(); await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    PdfDocumentEntry entry = Assert.Single(handler.PdfDocuments);
    var issues = new List<PdfIssueKind?>();
    entry.Model.PropertyChanged += (_, _) => issues.Add(entry.Model.TerminalIssue);
    fixture.Decision = PdfCloseDecision.Discard;
    WorkbenchCommandOutcome result = await handler.ExecuteAsync(new PdfBoundCommand(entry.Id, new ClosePdfCommand()), CancellationToken.None);
    Assert.Null(result.Error); Assert.Empty(handler.PdfDocuments); Assert.Single(fixture.Client.Closed);
    Assert.DoesNotContain(PdfIssueKind.Cancelled, issues); Assert.Empty(fixture.Client.Cancelled);
  }

  [Fact]
  public async Task IdleCancelPreservesUnconfirmedSaveRecoveryBoundary()
  {
    var client = new Client { SaveError = new IOException("synthetic lost save response") };
    PdfViewModel model = Model(client); await model.OpenPathAsync("source.pdf", CancellationToken.None);
    Assert.Equal(PdfSaveDisposition.Unconfirmed, (await model.SaveAsync("target.pdf", CancellationToken.None)).Disposition);
    var before = (model.SessionId, model.FilePath, model.Revision, model.IsModified, model.Status, model.Summary, model.TerminalIssue);
    await model.CancelAndSettleAsync();
    Assert.True(model.IsSettling);
    Assert.Equal(before, (model.SessionId, model.FilePath, model.Revision, model.IsModified, model.Status, model.Summary, model.TerminalIssue));
    Assert.Equal(PdfSaveDisposition.Rejected, (await model.SaveAsync("target.pdf", CancellationToken.None)).Disposition);
    Assert.Single(client.Saves); Assert.Empty(client.Cancelled);
  }

  [Fact]
  public async Task ExitCancelKeepsSessionsAndCloseFailureCanRetry()
  {
    using var fixture = new Fixture();
    await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    PdfDocumentEntry entry = Assert.Single(handler.PdfDocuments);
    fixture.Decision = PdfCloseDecision.Cancel;
    Assert.False(await handler.RequestCloseAllPdfAsync()); Assert.Empty(fixture.Client.Closed); Assert.Single(handler.PdfDocuments);
    fixture.Decision = PdfCloseDecision.Discard; fixture.Client.FailClose = true;
    Assert.False(await handler.RequestCloseAllPdfAsync()); Assert.NotNull(entry.CloseError); Assert.Single(handler.PdfDocuments);
    fixture.Client.FailClose = false;
    Assert.True(await handler.RequestCloseAllPdfAsync()); Assert.Empty(handler.PdfDocuments);
  }

  [Fact]
  public async Task SettlementWaitsForNonCancelableSaveAndLimitDoesNotRemoveDocuments()
  {
    var client = new Client { PendingSave = new(TaskCreationOptions.RunContinuationsAsynchronously) };
    PdfViewModel model = Model(client); await model.OpenPathAsync("source.pdf", CancellationToken.None);
    Task<PdfSaveResult> save = model.SaveAsync("target.pdf", CancellationToken.None);
    await client.SaveEntered.Task; Task settled = model.CancelAndSettleAsync();
    Assert.False(settled.IsCompleted);
    client.PendingSave.SetResult(Path.GetFullPath("target.pdf"));
    Assert.True((await save).Saved); await settled; Assert.False(model.IsModified);
    var workspace = new PdfWorkspace();
    for (int i = 0; i < PdfWorkspace.MaxDocuments; i++) workspace.Add(Model(client));
    Assert.Throws<InvalidOperationException>(() => workspace.Add(Model(client)));
    Assert.Equal(16, workspace.Documents.Count);
  }

  [Fact]
  public async Task ExitReviewLateBoundCommandsFailAsReceiptsWithoutThrowing()
  {
    using var fixture = new Fixture();
    await using var handler = fixture.Handler();
    // 经实际 application 边界（桥接层下一跳）验证：失败回执而非异常，
    // 宿主只把异常升级为全局恢复面板，回执不会隐藏工作台。
    await using var application = new WorkbenchApplication(
      (string[])["pdf.open", "pdf.rotate", "pdf.save"], WorkbenchRoute.Pdf, handler);
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    PdfDocumentEntry entry = Assert.Single(handler.PdfDocuments);
    // 退出审阅真实挂起在关闭确认上。
    fixture.DecisionPending = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<bool> exiting = handler.RequestCloseAllPdfAsync();
    try
    {
      Assert.False(exiting.IsCompleted);
      // 退出确认挂起时迟到的位置更新：失败回执，不写入条目预览。
      WorkbenchCommandReceipt latePosition = await application.ExecuteAsync(
        new WorkbenchCommandEnvelope(Guid.NewGuid(), new PdfBoundCommand(entry.Id,
          new SetPdfPreviewPositionCommand(new PdfPreviewPosition(Draft: "exit-draft", Revision: entry.Model.Revision, Page: 0)))),
        CancellationToken.None);
      Assert.False(latePosition.Ok);
      Assert.NotEqual("exit-draft", entry.Preview.Draft);
      // 已关闭/未知文档 ID：失败回执，不抛。
      WorkbenchCommandReceipt closedId = await application.ExecuteAsync(
        new WorkbenchCommandEnvelope(Guid.NewGuid(), new PdfBoundCommand("00000000000000000000000000000000", new SavePdfCommand())),
        CancellationToken.None);
      Assert.False(closedId.Ok);
      // 被拒命令没有产生远端副作用。
      Assert.Empty(fixture.Client.Saves);
    }
    finally
    {
      // 红断言提前抛出时也放行挂起的关闭确认，避免退出流程悬挂。
      fixture.DecisionPending.TrySetResult(PdfCloseDecision.Cancel);
      await exiting;
    }
    // 用户取消退出后原会话仍可用；旧 revision 的迟到写命令在退出窗口外
    // 命中修订门：失败回执，不产生远端副作用。
    Assert.Same(entry, Assert.Single(handler.PdfDocuments));
    Assert.True(entry.Model.HasSession);
    WorkbenchCommandReceipt staleRevision = await application.ExecuteAsync(
      new WorkbenchCommandEnvelope(Guid.NewGuid(), new PdfBoundCommand(entry.Id,
        new RotatePdfCommand(90), entry.Model.Revision - 1)),
      CancellationToken.None);
    Assert.False(staleRevision.Ok);
    Assert.Empty(fixture.Client.Saves);
    WorkbenchCommandOutcome reactivated = await handler.ExecuteAsync(
      new PdfBoundCommand(entry.Id, new ActivatePdfDocumentCommand()), CancellationToken.None);
    Assert.Null(reactivated.Error);
    Assert.Equal(entry.Id, Assert.IsType<PdfWorkbenchState>(Assert.Single(reactivated.States)).DocumentId);
  }

  [Fact]
  public async Task UnconfirmedExportKeepsTargetAndRetryDoesNotDuplicate()
  {
    var client = new Client(); var workspace = new PdfWorkspace();
    for (int i = 0; i < 3; i++)
    { var model = Model(client); await model.OpenPathAsync(Path.Combine(Path.GetTempPath(), $"unconfirmed-{i}.pdf"), CancellationToken.None); workspace.Add(model); }
    string directory = Path.Combine(Path.GetTempPath(), $"t4-unconfirmed-{Guid.NewGuid():N}"); Directory.CreateDirectory(directory);
    // 中间文档在服务端提交副本后丢失响应（本地合成 target 已存在）；
    // 末尾文档是真正的失败项。
    PdfDocumentEntry unconfirmed = workspace.Documents[1];
    client.ThrowCopyAfterSubmit = unconfirmed.Model.SessionId;
    client.FailCopy = workspace.Documents[2].Model.SessionId;
    await workspace.ExportAsync(directory, false, false, () => { }, CancellationToken.None);
    Assert.Equal((string[])["saved", "unconfirmed", "failed"], workspace.ExportItems.Select(item => item.Status));
    // 未确认项保留真实目标与明确反馈，dirty 不因未确认被清除。
    string target = workspace.ExportItems[1].Output!;
    Assert.Equal(Path.Combine(directory, "unconfirmed-1.pdf"), target);
    Assert.Contains("未确认", workspace.ExportItems[1].Error);
    Assert.True(File.Exists(target));
    Assert.All(workspace.Documents, entry => Assert.True(entry.Model.IsModified));
    // 重试只重发真正失败项：未确认项不第二次提交，也不换目标生成副本。
    client.ThrowCopyAfterSubmit = null; client.FailCopy = null;
    await workspace.ExportAsync(directory, false, true, () => { }, CancellationToken.None);
    Assert.Equal((string[])["saved", "unconfirmed", "saved"], workspace.ExportItems.Select(item => item.Status));
    Assert.Equal(target, workspace.ExportItems[1].Output);
    Assert.Equal(1, client.Saves.Count(save => string.Equals(save.Path, target, StringComparison.OrdinalIgnoreCase)));
    Assert.True(unconfirmed.Model.IsModified);
  }

  [Fact]
  public async Task LateRotationDoesNotRevokeAnotherDocumentsWindowAndExitCancelsBeforeSettlement()
  {
    using var fixture = new Fixture(70);
    await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "first.pdf")), CancellationToken.None);
    PdfDocumentEntry first = Assert.Single(handler.PdfDocuments);
    fixture.Client.PendingRotate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<WorkbenchCommandOutcome> rotating = handler.ExecuteAsync(new PdfBoundCommand(first.Id, new RotatePdfCommand(90)), CancellationToken.None).AsTask();
    await fixture.Client.RotateEntered.Task;
    var opened = await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "second.pdf")), CancellationToken.None);
    PdfWorkbenchState secondState = Assert.IsType<PdfWorkbenchState>(Assert.Single(opened.States));
    string url = secondState.Pages![0].Thumbnail!.Url;
    fixture.Client.PendingRotate.SetResult(new PdfMutateResult(70));
    PdfWorkbenchState late = Assert.IsType<PdfWorkbenchState>(Assert.Single((await rotating).States));
    Assert.Equal(secondState.DocumentId, late.DocumentId);
    Assert.Equal(url, late.Pages![0].Thumbnail!.Url);
    Assert.Equal(64, Directory.GetFiles(fixture.Root, "*.png", SearchOption.AllDirectories).Length);
    await using (var resource = await fixture.Broker.OpenAsync(new Uri(url), TestContext.Current.CancellationToken)) Assert.True(resource.ContentLength > 0);
    fixture.Client.PendingRotate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Client.RotateEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<WorkbenchCommandOutcome> settlingWrite = handler.ExecuteAsync(new PdfBoundCommand(secondState.DocumentId!, new RotatePdfCommand(90)), CancellationToken.None).AsTask();
    await fixture.Client.RotateEntered.Task;
    fixture.Decision = PdfCloseDecision.Cancel;
    Task<bool> exiting = handler.RequestCloseAllPdfAsync();
    Assert.Contains(handler.PdfDocuments.Last().Model.SessionId!, fixture.Client.Cancelled);
    Assert.False(exiting.IsCompleted);
    fixture.Client.PendingRotate.SetResult(new PdfMutateResult(70));
    await settlingWrite;
    Assert.False(await exiting);
    Assert.Equal(2, handler.PdfDocuments.Count);
  }

  [Fact]
  public async Task FailedOpensDoNotConsumeSlotsAndEmptyWorkspaceSettingsAreBound()
  {
    using var fixture = new Fixture();
    await using var handler = fixture.Handler();
    fixture.Client.FailOpen = true;
    PdfWorkbenchState empty = Assert.IsType<PdfWorkbenchState>(Assert.Single((await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "bad.pdf")), CancellationToken.None)).States));
    Assert.Empty(handler.PdfDocuments); Assert.NotNull(empty.DocumentId);
    var parameters = new PdfProcessingSettings(RenderDpi: 144);
    await handler.ExecuteAsync(new PdfBoundCommand(empty.DocumentId!, new SetPdfProcessingSettingsCommand(parameters), 0), CancellationToken.None);
    Assert.Equal(144, Assert.Single(handler.PdfDocuments).Model.ProcessingSettings.RenderDpi);
    fixture.Client.FailOpen = false;
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "good.pdf")), CancellationToken.None);
    PdfDocumentEntry retained = Assert.Single(handler.PdfDocuments);
    fixture.Client.FailOpen = true;
    for (int attempt = 0; attempt < PdfWorkspace.MaxDocuments + 2; attempt++)
    {
      await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "bad.pdf")), CancellationToken.None);
      await handler.ExecuteAsync(new PdfBoundCommand(retained.Id, new ActivatePdfDocumentCommand()), CancellationToken.None);
      Assert.Same(retained, Assert.Single(handler.PdfDocuments));
      Assert.True(retained.Model.HasSession);
    }
    Assert.NotEqual(empty.DocumentId, retained.Id);
  }

  [Fact]
  public async Task CancelDuringUnknownPdfReceiptKeepsScopeAndExplainsClose()
  {
    using var fixture = new Fixture { Decision = PdfCloseDecision.Discard };
    CancellationToken ct = TestContext.Current.CancellationToken;
    var accepted = new TaskCompletionSource<SubmitRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
    var reply = new TaskCompletionSource<JobRef>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Client.RenderPage = _ => Task.FromResult(InferenceClientStub.TestPng);
    fixture.Client.SubmitRecognition = (request, token) =>
    {
      accepted.SetResult(request);
      return reply.Task.WaitAsync(token);
    };
    await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "unknown.pdf")), ct);
    PdfDocumentEntry entry = Assert.Single(handler.PdfDocuments);
    var pending = new TaskCompletionSource<PdfWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    var unknown = new TaskCompletionSource<PdfWorkbenchState>(TaskCreationOptions.RunContinuationsAsynchronously);
    handler.StateChanged += state =>
    {
      if (state is PdfWorkbenchState { StatusCode: "pdf.cancelling" } requested) pending.TrySetResult(requested);
      if (state is PdfWorkbenchState { StatusCode: "pdf.ownershipUnknown" } unresolved) unknown.TrySetResult(unresolved);
    };

    Task running = entry.Model.StartOcrAsync([0], false, ct);
    string requestId;
    try
    {
      requestId = (await accepted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct)).RequestId;
      WorkbenchCommandOutcome outcome = await handler.ExecuteAsync(new PdfBoundCommand(entry.Id, new CancelPdfCommand()), ct);
      Assert.Null(outcome.Error);
      Assert.Empty(outcome.States);
      PdfWorkbenchState cancelling = await pending.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
      Assert.True(cancelling.IsBusy);
      Assert.Equal(entry.Id, cancelling.DocumentId);
      Assert.False(unknown.Task.IsCompleted);
    }
    finally { reply.TrySetException(new IOException("Synthetic submit receipt lost")); }
    await running.WaitAsync(TimeSpan.FromSeconds(5), ct);

    PdfWorkbenchState unsettled = await unknown.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    Assert.Equal(entry.Id, unsettled.DocumentId);
    Assert.Contains(requestId, unsettled.Summary);
    Assert.True(entry.Model.IsSettling);
    var closed = await handler.ExecuteAsync(new PdfBoundCommand(entry.Id, new ClosePdfCommand()), ct);
    Assert.Null(closed.Error);
    PdfWorkbenchState outcomeAfterClose = Assert.IsType<PdfWorkbenchState>(Assert.Single(closed.States));
    Assert.Equal("pdf.ownershipUnknown", outcomeAfterClose.StatusCode);
    Assert.Contains(requestId, outcomeAfterClose.Summary);
    Assert.Empty(handler.PdfDocuments);
    Assert.Single(fixture.Client.Closed);
  }

  [Fact]
  public async Task CancelledLateOpenWithFailedRemoteCloseRemainsVisibleAndRetryable()
  {
    using var fixture = new Fixture();
    await using var handler = fixture.Handler();
    fixture.Client.PendingOpen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    string path = Path.Combine(fixture.Root, "late.pdf");
    Task<WorkbenchCommandOutcome> opening = handler.ExecuteAsync(new OpenDroppedPdfCommand(path), CancellationToken.None).AsTask();
    await fixture.Client.OpenEntered.Task;
    PdfDocumentEntry entry = Assert.Single(handler.PdfDocuments);
    fixture.Client.FailClose = true;
    await handler.ExecuteAsync(new PdfBoundCommand(entry.Id, new CancelPdfCommand()), CancellationToken.None);
    fixture.Client.PendingOpen.SetResult(fixture.Client.OpenResult(path));
    PdfWorkbenchState failed = Assert.IsType<PdfWorkbenchState>(Assert.Single((await opening).States));
    Assert.False(entry.Model.HasSession); Assert.True(entry.Model.HasRemoteSession);
    Assert.Equal(entry.Id, Assert.Single(failed.Documents!).DocumentId);
    Assert.True(Assert.Single(failed.Documents!).CloseFailed);
    // 只剩 _unclosedSession/RequestedPath 的条目：同一路径再次打开激活既有条目，
    // 不创建第二份文档/远端会话，保留可重试关闭入口。
    WorkbenchCommandOutcome reopen = await handler.ExecuteAsync(new OpenDroppedPdfCommand(path), CancellationToken.None);
    Assert.Null(reopen.Error);
    Assert.Same(entry, Assert.Single(handler.PdfDocuments));
    Assert.Equal(1, fixture.Client.Opens);
    fixture.Client.FailClose = false;
    await handler.ExecuteAsync(new PdfBoundCommand(entry.Id, new ClosePdfCommand()), CancellationToken.None);
    Assert.Empty(handler.PdfDocuments); Assert.Single(fixture.Client.Closed);
  }

  [Fact]
  public async Task ExitReviewRejectsOpenEntriesAndLatePickerReturn()
  {
    using var fixture = new Fixture();
    await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    PdfDocumentEntry entry = Assert.Single(handler.PdfDocuments);
    // 退出审阅开始前，普通打开入口已经进入 picker 等待。
    var pick = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Source.PendingPick = pick;
    Task<WorkbenchCommandOutcome> picking = handler.ExecuteAsync(new OpenPdfCommand(), CancellationToken.None).AsTask();
    // 退出审阅真实挂起在关闭确认上。
    var decision = new TaskCompletionSource<PdfCloseDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.DecisionPending = decision;
    Task<bool> exiting = handler.RequestCloseAllPdfAsync();
    try
    {
      Assert.False(exiting.IsCompleted);
      // 审阅中：拖入打开被拒绝，不新增条目也不发远端 open。
      WorkbenchCommandOutcome dropped = await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "late.pdf")), CancellationToken.None);
      Assert.NotNull(dropped.Error);
      Assert.Single(handler.PdfDocuments); Assert.Equal(1, fixture.Client.Opens);
      // 审阅前已打开的 picker 迟到返回：在实际加入入口重查并拒绝。
      pick.SetResult(Path.Combine(fixture.Root, "late.pdf"));
      WorkbenchCommandOutcome late = await picking;
      Assert.NotNull(late.Error);
      Assert.Single(handler.PdfDocuments); Assert.Equal(1, fixture.Client.Opens);
      // 用户取消退出：原会话保持，等待用户决定。
      decision.SetResult(PdfCloseDecision.Cancel);
      Assert.False(await exiting);
      Assert.Same(entry, Assert.Single(handler.PdfDocuments));
      Assert.True(entry.Model.HasSession);
    }
    finally
    {
      // 红断言提前抛出时也排空挂起的 picker/退出流程，避免悬挂。
      pick.TrySetResult(null);
      decision.TrySetResult(PdfCloseDecision.Cancel);
      await picking;
      await exiting;
    }
  }

  [Fact]
  public async Task RequestedPathClaimsOpeningEntryAndSaveAsOldSourceReopensIndependently()
  {
    using var fixture = new Fixture();
    await using var handler = fixture.Handler();
    string path = Path.Combine(fixture.Root, "source.pdf");
    fixture.Client.PendingOpen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<WorkbenchCommandOutcome> opening = handler.ExecuteAsync(new OpenDroppedPdfCommand(path), CancellationToken.None).AsTask();
    await fixture.Client.OpenEntered.Task;
    PdfDocumentEntry openingEntry = Assert.Single(handler.PdfDocuments);
    try
    {
      // 正在打开中的条目按 RequestedPath 判重：激活既有条目，不二次远端打开、
      // 不占用第二个文档槽位。先派发重复打开再放行远端结果，两条实现路径都有界。
      Task<WorkbenchCommandOutcome> duplicate = handler.ExecuteAsync(new OpenDroppedPdfCommand(path), CancellationToken.None).AsTask();
      Assert.False(opening.IsCompleted);
      fixture.Client.PendingOpen.SetResult(fixture.Client.OpenResult(path));
      await opening;
      WorkbenchCommandOutcome repeated = await duplicate;
      Assert.Null(repeated.Error);
      Assert.Same(openingEntry, Assert.Single(handler.PdfDocuments));
      Assert.Equal(1, fixture.Client.Opens);
      Assert.True(openingEntry.Model.HasSession);
      // SaveAs 成功后以 Model.FilePath 为当前目标；旧源 RequestedPath 不再抢占，
      // 可以作为独立文档重新打开。
      await handler.ExecuteAsync(new PdfBoundCommand(openingEntry.Id, new SavePdfAsCommand()), CancellationToken.None);
      Assert.Equal(fixture.SaveTarget, openingEntry.Model.FilePath);
      await handler.ExecuteAsync(new OpenDroppedPdfCommand(path), CancellationToken.None);
      Assert.Equal(2, handler.PdfDocuments.Count);
      PdfDocumentEntry reopened = handler.PdfDocuments.Last();
      Assert.NotSame(openingEntry, reopened);
      Assert.Equal(path, reopened.Model.FilePath);
    }
    finally
    {
      // 红断言提前抛出时也放行仍在等待的远端 open，避免悬挂。
      fixture.Client.PendingOpen.TrySetResult(fixture.Client.OpenResult(path));
    }
  }

  [Theory]
  [InlineData("drop", true)]
  [InlineData("picker", true)]
  [InlineData("duplicate", true)]
  [InlineData("drop", false)]
  public async Task ActualAddBoundaryWaitsForLatestPreviewAndFailureKeepsDocument(string route, bool confirmed)
  {
    using var fixture = new Fixture(); await using var handler = fixture.Handler();
    await using var application = new WorkbenchApplication((string[])["pdf.open"], WorkbenchRoute.Pdf, handler);
    string original = Path.Combine(fixture.Root, "a.pdf");
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(original), CancellationToken.None);
    PdfDocumentEntry a = Assert.Single(handler.PdfDocuments);
    var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var entered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.PreviewFlush = id => { entered.TrySetResult(id); return pending.Task; };
    string target = route == "duplicate" ? original : Path.Combine(fixture.Root, "b.pdf");
    Task<WorkbenchCommandReceipt> adding;
    if (route == "picker")
    {
      fixture.Source.PendingPick = new(TaskCreationOptions.RunContinuationsAsynchronously);
      adding = application.ExecuteAsync(new WorkbenchCommandEnvelope(Guid.NewGuid(), new OpenPdfCommand()), CancellationToken.None).AsTask();
      Assert.False(entered.Task.IsCompleted);
      // 文件选择器等待期间仍编辑：必须在 picker 返回后的实际切换点再排空。
      fixture.Source.PendingPick.SetResult(target);
    }
    else adding = application.ExecuteAsync(new WorkbenchCommandEnvelope(Guid.NewGuid(), new OpenDroppedPdfCommand(target)), CancellationToken.None).AsTask();
    Assert.Equal(a.Id, await entered.Task); Assert.False(adding.IsCompleted); Assert.Equal(1, fixture.Client.Opens);
    await handler.ExecuteAsync(new PdfBoundCommand(a.Id, new SetPdfPreviewPositionCommand(
      new PdfPreviewPosition(Draft: "LATEST AFTER PICKER211", Revision: a.Model.Revision, Page: 0))), CancellationToken.None);
    pending.SetResult(confirmed); WorkbenchCommandReceipt receipt = await adding;
    Assert.Equal(confirmed, receipt.Ok);
    Assert.Equal(confirmed && route != "duplicate" ? 2 : 1, fixture.Client.Opens);
    fixture.PreviewFlush = null;
    WorkbenchCommandOutcome back = await handler.ExecuteAsync(new PdfBoundCommand(a.Id, new ActivatePdfDocumentCommand()), CancellationToken.None);
    Assert.Equal("LATEST AFTER PICKER211", Assert.IsType<PdfWorkbenchState>(Assert.Single(back.States)).PreviewPosition!.Draft);
  }

  [Fact]
  public async Task FirstPickerOpenHasNoPreviewToFlushOrStaleEmptyIdentityToMatch()
  {
    using var fixture = new Fixture(); await using var handler = fixture.Handler();
    fixture.PreviewFlush = _ => throw new InvalidOperationException("No remote PDF means no pending editor");
    fixture.Source.PendingPick = new(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Source.PendingPick.SetResult(Path.Combine(fixture.Root, "first.pdf"));
    Assert.Null((await handler.ExecuteAsync(new OpenPdfCommand(), CancellationToken.None)).Error);
    Assert.True(Assert.Single(handler.PdfDocuments).Model.HasSession);
  }

  [Fact]
  public async Task FirstPickerDefersSettingsReadAndDocumentRegistrationUntilConfirmed()
  {
    using var fixture = new Fixture();
    PortableLayout layout = PortableLayout.Resolve(Path.Combine(fixture.Root, "VibeOCR.Next.exe"), "production");
    Directory.CreateDirectory(Path.GetDirectoryName(layout.ConfigFile)!);
    await using var handler = fixture.Handler(optionsLayout: layout);
    // 设置文件损坏：若在 picker 之前同步读设置并注册文档，OpenPdfCommand 会在
    // 选择器确认前就失败并留下空条目。
    File.WriteAllText(layout.ConfigFile, "[]");
    var pick = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Source.PendingPick = pick;
    Task<WorkbenchCommandOutcome> picking = handler.ExecuteAsync(new OpenPdfCommand(), CancellationToken.None).AsTask();
    try
    {
      // 等待期间：只有承载选择器的不注册临时模型，没有工作区条目、没有远端 open。
      Assert.False(picking.IsCompleted);
      Assert.Equal(1, fixture.ModelCreates);
      Assert.Empty(handler.PdfDocuments); Assert.Equal(0, fixture.Client.Opens);
      // 取消：不读设置、不注册文档，回到空工作台状态。
      pick.SetResult(null);
      PdfWorkbenchState cancelled = Assert.IsType<PdfWorkbenchState>(Assert.Single((await picking).States));
      Assert.Equal("pdf.empty", cancelled.StatusCode);
      Assert.Equal(handler.Pdf.EmptyPdfState().DocumentId, cancelled.DocumentId);
      Assert.Empty(cancelled.Documents!);
      Assert.Empty(handler.PdfDocuments); Assert.Equal(1, fixture.ModelCreates); Assert.Equal(0, fixture.Client.Opens);
    }
    finally
    {
      // 红断言提前抛出时也排空挂起的 picker，避免悬挂。
      pick.TrySetResult(null);
      await picking;
    }
    // 确认后才读设置并注册文档，且读取的是确认当时的最新的设置。
    File.WriteAllText(layout.ConfigFile, "{\"pdf_processing\":{\"render_dpi\":144}}");
    fixture.Source.PendingPick = new(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Source.PendingPick.SetResult(Path.Combine(fixture.Root, "first.pdf"));
    WorkbenchCommandOutcome opened = await handler.ExecuteAsync(new OpenPdfCommand(), CancellationToken.None);
    Assert.Null(opened.Error);
    PdfDocumentEntry entry = Assert.Single(handler.PdfDocuments);
    Assert.True(entry.Model.HasSession); Assert.Equal(144, entry.Model.ProcessingSettings.RenderDpi);
    // 每次选择只创建一个模型，确认后复用它注册文档。
    Assert.Equal(2, fixture.ModelCreates); Assert.Equal(1, fixture.Client.Opens);
  }

  [Fact]
  public async Task ActiveDocumentDriftDuringNativeFlushRejectsAddWithoutOpeningOrSwitching()
  {
    using var fixture = new Fixture(); await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    PdfDocumentEntry a = handler.PdfDocuments[0];
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "b.pdf")), CancellationToken.None);
    PdfDocumentEntry b = handler.PdfDocuments[1];
    await handler.ExecuteAsync(new PdfBoundCommand(a.Id, new ActivatePdfDocumentCommand()), CancellationToken.None);
    var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.PreviewFlush = id => { Assert.Equal(a.Id, id); return pending.Task; };
    Task<WorkbenchCommandOutcome> adding = handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "c.pdf")), CancellationToken.None).AsTask();
    Assert.False(adding.IsCompleted);
    await handler.ExecuteAsync(new PdfBoundCommand(b.Id, new ActivatePdfDocumentCommand()), CancellationToken.None);
    pending.SetResult(true); Assert.NotNull((await adding).Error); Assert.Equal(2, fixture.Client.Opens);
    WorkbenchCommandOutcome state = await handler.ExecuteAsync(new PdfBoundCommand(b.Id, new ActivatePdfDocumentCommand()), CancellationToken.None);
    Assert.Equal(b.Id, Assert.IsType<PdfWorkbenchState>(Assert.Single(state.States)).DocumentId);
  }

  [Fact]
  public async Task PreviewPositionStoresPerDocumentSilentlyAndValidatesLateWrites()
  {
    using var fixture = new Fixture();
    await using var handler = fixture.Handler();
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "a.pdf")), CancellationToken.None);
    PdfDocumentEntry first = handler.PdfDocuments[0];
    // 活动文档：保存位置但不回发完整 PDF 状态（避免高频位置更新回声）。
    WorkbenchCommandOutcome active = await handler.ExecuteAsync(new PdfBoundCommand(first.Id,
      new SetPdfPreviewPositionCommand(new PdfPreviewPosition(Left: 5, Top: 6, Draft: "d1", Revision: first.Model.Revision, Page: 0))), CancellationToken.None);
    Assert.Null(active.Error); Assert.Empty(active.States);
    await handler.ExecuteAsync(new OpenDroppedPdfCommand(Path.Combine(fixture.Root, "b.pdf")), CancellationToken.None);
    PdfDocumentEntry second = handler.PdfDocuments[1];
    Assert.Same(second, handler.PdfDocuments.Last());
    // 已切走后迟到的最后位置：允许写入已知非活动条目，仍不发布状态。
    WorkbenchCommandOutcome late = await handler.ExecuteAsync(new PdfBoundCommand(first.Id,
      new SetPdfPreviewPositionCommand(new PdfPreviewPosition(Left: 7, Top: 8, Draft: "d2", Revision: first.Model.Revision, Page: 0))), CancellationToken.None);
    Assert.Null(late.Error); Assert.Empty(late.States);
    // 过期修订/越界页码的迟到值被忽略，不覆盖已知位置。
    await handler.ExecuteAsync(new PdfBoundCommand(first.Id,
      new SetPdfPreviewPositionCommand(new PdfPreviewPosition(Draft: "stale", Revision: first.Model.Revision + 5, Page: 0))), CancellationToken.None);
    await handler.ExecuteAsync(new PdfBoundCommand(first.Id,
      new SetPdfPreviewPositionCommand(new PdfPreviewPosition(Draft: "stale-page", Revision: first.Model.Revision, Page: first.Model.PageCount + 1))), CancellationToken.None);
    // 未知文档 ID 仍按入口门拒绝：预期冲突以失败回执返回（经既有错误边界），
    // 不再以异常穿透桥接层触发全局 WebView 恢复面板。
    WorkbenchCommandOutcome unknown = await handler.ExecuteAsync(new PdfBoundCommand("00000000000000000000000000000000",
      new SetPdfPreviewPositionCommand(new PdfPreviewPosition(Draft: "x", Revision: 0, Page: 0))), CancellationToken.None);
    Assert.NotNull(unknown.Error);
    Assert.Equal("desktop_command_failed", unknown.Error.Code);
    Assert.Equal(WorkbenchProblemCategory.Unavailable, unknown.Error.Category);
    // 切回后恢复的是最后被接受的位置/草稿。
    WorkbenchCommandOutcome back = await handler.ExecuteAsync(new PdfBoundCommand(first.Id, new ActivatePdfDocumentCommand()), CancellationToken.None);
    PdfWorkbenchState state = Assert.IsType<PdfWorkbenchState>(Assert.Single(back.States));
    Assert.Equal(first.Id, state.DocumentId);
    Assert.Equal("d2", state.PreviewPosition!.Draft);
    Assert.Equal(7, state.PreviewPosition.Left); Assert.Equal(8, state.PreviewPosition.Top);
  }

  [Fact]
  public async Task LegacyRuntimeRejectsSaveAsAndCopyBeforeSendingRequests()
  {
    var client = new Client(); var model = new PdfViewModel(client, new Source());
    await model.OpenPathAsync("source.pdf", CancellationToken.None);
    Assert.Equal(PdfSaveDisposition.Rejected, (await model.SaveAsAsync("target.pdf", CancellationToken.None)).Disposition);
    Assert.Equal(PdfSaveDisposition.Rejected, (await model.ExportCopyAsync("copy.pdf", model.Revision, model.ProcessingSettings, CancellationToken.None)).Disposition);
    Assert.Empty(client.Saves); Assert.True(model.IsModified); Assert.Equal("source.pdf", model.FilePath);
  }

  [Theory]
  [InlineData("overwrite", false, true)]
  [InlineData("rebind", false, true)]
  [InlineData("copy", false, true)]
  [InlineData("overwrite", true, true)]
  [InlineData("rebind", true, true)]
  [InlineData("copy", true, true)]
  [InlineData("copy", true, false)]
  [InlineData("rebind", true, false)]
  [InlineData("overwrite", false, false)]
  public async Task SaveOutcomeTraversesHttpClientAndPreservesRecoveryState(string mode, bool committed, bool usable)
  {
    string target = Path.GetFullPath("outcome-target.pdf");
    var handler = new SaveOutcomeHandler(target, committed, usable);
    await using var transport = new InferenceHttpClient(new Uri("http://127.0.0.1:1"), "token", handler);
    var client = new Client { SaveClient = transport }; var model = Model(client);
    await model.OpenPathAsync("source.pdf", CancellationToken.None);
    PdfSaveResult result = mode == "rebind" ? await model.SaveAsAsync(target, CancellationToken.None)
      : mode == "copy" ? await model.ExportCopyAsync(target, model.Revision, model.ProcessingSettings, CancellationToken.None)
      : await model.SaveAsync(target, CancellationToken.None);
    Assert.Equal(committed ? PdfSaveDisposition.Saved : PdfSaveDisposition.Failed, result.Disposition);
    Assert.Equal(!committed || mode == "copy", model.IsModified);
    Assert.Equal(committed && mode == "rebind" ? target : "source.pdf", model.FilePath);
    Assert.Equal(!usable, model.IsSettling);
    Assert.Single(client.Saves);
    Assert.Contains(committed ? "已写入磁盘" : "保存未提交", committed ? model.Summary : model.Status);
    if (usable && !committed)
    {
      client.SaveClient = null;
      Assert.Equal(PdfSaveDisposition.Saved, (await model.SaveAsAsync(Path.GetFullPath("retry.pdf"), CancellationToken.None)).Disposition);
    }
  }

  [Theory]
  [InlineData("missing")]
  [InlineData("boolean")]
  [InlineData("session")]
  [InlineData("target")]
  [InlineData("recovery")]
  [InlineData("reason")]
  public async Task InvalidSaveOutcomeRemainsUnconfirmedAndBlocksRetry(string malformed)
  {
    string target = Path.GetFullPath("outcome-target.pdf");
    await using var transport = new InferenceHttpClient(new Uri("http://127.0.0.1:1"), "token", new SaveOutcomeHandler(target, false, true, malformed));
    var client = new Client { SaveClient = transport }; var model = Model(client);
    await model.OpenPathAsync("source.pdf", CancellationToken.None);
    Assert.Equal(PdfSaveDisposition.Unconfirmed, (await model.SaveAsync(target, CancellationToken.None)).Disposition);
    Assert.True(model.IsSettling); Assert.True(model.IsModified); Assert.Equal("source.pdf", model.FilePath);
    Assert.Equal(PdfSaveDisposition.Rejected, (await model.SaveAsAsync(target, CancellationToken.None)).Disposition);
    Assert.Single(client.Saves);
  }

  private sealed class SaveOutcomeHandler(string path, bool committed, bool usable, string? malformed = null) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      var detail = new Dictionary<string, object?> { ["reason_code"] = "pdf_save_outcome", ["committed"] = committed, ["session_usable"] = usable, ["path"] = path };
      if (malformed == "missing") detail.Remove("committed");
      if (malformed == "boolean") detail["committed"] = "false";
      if (malformed == "session") detail["session_usable"] = 1;
      if (malformed == "target") detail["path"] = Path.GetFullPath("another.pdf");
      if (malformed == "recovery") detail["recovery_path"] = null;
      if (malformed == "reason") detail["reason_code"] = "unknown";
      string json = JsonSerializer.Serialize(new { schema_version = 2, instance_id = "test", code = "INTERNAL_ERROR", message = "save failed", retryable = false, category = "internal", detail });
      return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") });
    }
  }

  private static PdfViewModel Model(Client client, Source? source = null)
  { var model = new PdfViewModel(client, source ?? new Source()); model.SetInspectionCapabilities((string[])["pdf.copy-export.v1"]); return model; }
  private sealed class Source : IPdfFileSource
  {
    public TaskCompletionSource<string?>? PendingPick { get; set; }
    public Task<string?> PickFileAsync(CancellationToken ct) => PendingPick?.Task ?? Task.FromResult<string?>(null);
  }
  private sealed class Client(int pageCount = 2) : InferenceClientStub
  {
    public List<(string Session, string Path)> Saves { get; } = [];
    public List<(string Session, string Path, int[] Pages, bool Compress)> PageCopies { get; } = [];
    public List<string> Closed { get; } = [];
    public List<string> Cancelled { get; } = [];
    public TaskCompletionSource<PdfMutateResult>? PendingRotate { get; set; }
    public TaskCompletionSource RotateEntered { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override Task<PdfMutateResult> RotatePdfPagesAsync(string sessionId, int[] pages, int angle, CancellationToken ct)
    { RotateEntered.TrySetResult(); return PendingRotate?.Task ?? Task.FromResult(new PdfMutateResult(pageCount)); }
    public override Task CancelPdfAsync(string sessionId, CancellationToken ct) { Cancelled.Add(sessionId); return Task.CompletedTask; }
    public TaskCompletionSource<string>? PendingSave { get; set; }
    public TaskCompletionSource SaveEntered { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string? FailCopy { get; set; }
    public string? ThrowCopyAfterSubmit { get; set; }
    public Exception? SaveError { get; set; }
    public IInferenceClient? SaveClient { get; set; }
    public bool FailClose { get; set; }
    public bool FailOpen { get; set; }
    public int Opens { get; private set; }
    public TaskCompletionSource<PdfSessionOpenResult>? PendingOpen { get; set; }
    public TaskCompletionSource OpenEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public PdfSessionOpenResult OpenResult(string path) => new(Guid.NewGuid().ToString("N"), pageCount, path,
      new Wire.PdfDocumentMirror { IsModified = true, Pages = Enumerable.Range(0, pageCount).Select(index => new Wire.PdfPageInfoMirror { PageIndex = index, Rect = (JsonElement[])[JsonSerializer.SerializeToElement(0), JsonSerializer.SerializeToElement(0), JsonSerializer.SerializeToElement(612), JsonSerializer.SerializeToElement(792)] }).ToArray() });
    public override Task<PdfSessionOpenResult> OpenPdfSessionAsync(string path, string? password, CancellationToken ct)
    {
      Opens++; OpenEntered.TrySetResult();
      if (FailOpen && Path.GetFileName(path) == "bad.pdf") throw new InferenceClientException(HttpV2ErrorCode.ValidationError, "synthetic bad PDF", false);
      return PendingOpen?.Task ?? Task.FromResult(OpenResult(path));
    }
    public override Task<Wire.PdfDocumentMirror> GetPdfModelAsync(string sessionId, CancellationToken ct) => Task.FromResult(new Wire.PdfDocumentMirror { IsModified = true, Pages = Enumerable.Range(0, pageCount).Select(index => new Wire.PdfPageInfoMirror { PageIndex = index, Rect = (JsonElement[])[JsonSerializer.SerializeToElement(0), JsonSerializer.SerializeToElement(0), JsonSerializer.SerializeToElement(612), JsonSerializer.SerializeToElement(792)] }).ToArray() });
    public Func<int, Task<byte[]>>? RenderPage { get; set; }
    public Func<SubmitRequest, CancellationToken, Task<JobRef>>? SubmitRecognition { get; set; }
    public override Task<byte[]> RenderPdfPageAsync(string sessionId, int page, int size, CancellationToken ct) => RenderPage?.Invoke(page) ?? Task.FromResult(new byte[] { 1, 2, 3 });
    public override Task<JobRef> SubmitAsync(
      SubmitRequest request, IReadOnlyDictionary<string, SubmitUpload> uploads, CancellationToken ct) =>
      SubmitRecognition?.Invoke(request, ct) ?? base.SubmitAsync(request, uploads, ct);
    public override Task<string> ExportPdfPagesAsync(string sessionId, string path, IReadOnlyDictionary<string, JsonElement> settings, IReadOnlyList<int> pages, CancellationToken ct)
    {
      PageCopies.Add((sessionId, path, pages.ToArray(), settings["compress_on_save"].GetBoolean()));
      SaveEntered.TrySetResult();
      if (SaveError is { } error) throw error;
      return PendingSave?.Task ?? Task.FromResult(path);
    }

    public override Task<string> SavePdfOperationAsync(string sessionId, string path, IReadOnlyDictionary<string, JsonElement> settings, bool copyExport, bool rebindTarget, bool overwrite, CancellationToken ct)
    {
      Saves.Add((sessionId, path)); SaveEntered.TrySetResult();
      if (SaveClient is { } transport) return transport.SavePdfOperationAsync(sessionId, path, settings, copyExport, rebindTarget, overwrite, ct);
      if (SaveError is { } error) throw error;
      if (copyExport && ThrowCopyAfterSubmit == sessionId)
      { File.WriteAllBytes(path, [1, 2, 3, 4]); throw new IOException("synthetic response lost after commit"); }
      if (copyExport && FailCopy == sessionId) throw new InferenceClientException(HttpV2ErrorCode.ValidationError, "synthetic target collision", false);
      return PendingSave?.Task ?? Task.FromResult(path);
    }
    public override Task ClosePdfSessionAsync(string sessionId, CancellationToken ct)
    { if (FailClose) throw new IOException("synthetic close failure"); Closed.Add(sessionId); return Task.CompletedTask; }
  }
  private sealed class Fixture : IDisposable
  {
    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"vibeocr-t4-{Guid.NewGuid():N}");
    public int ModelCreates { get; private set; }
    public string SaveTarget => Path.Combine(Root, "saved.pdf");
    public Client Client { get; }
    public WorkbenchResourceBroker Broker { get; }
    private WorkbenchAnnotationStore Annotations { get; }
    public PdfCloseDecision Decision { get; set; } = PdfCloseDecision.Cancel;
    public TaskCompletionSource<PdfCloseDecision>? DecisionPending { get; set; }
    public Source Source { get; } = new();
    public Func<PdfDocumentEntry, Task<PdfCloseDecision>>? Confirm { get; set; }
    public Func<string, Task<bool>>? PreviewFlush { get; set; }
    public Func<Task<string?>>? SavePicker { get; set; }
    public Fixture(int pages = 2)
    { Directory.CreateDirectory(Root); Client = new(pages); Broker = new(Root); Annotations = new(Root); }
    public DesktopWorkbenchCommandHandler Handler(Func<Task<string?>>? pickPdfFolder = null, PortableLayout? optionsLayout = null) => new(
      () => throw new NotSupportedException(), () => throw new NotSupportedException(), () => throw new NotSupportedException(),
      () => { ModelCreates++; return Model(Client, Source); }, () => throw new NotSupportedException(), () => throw new NotSupportedException(), () => throw new NotSupportedException(),
      new DiagnosticsViewModel("test", new PrerequisiteReport([])), Broker, Root, static () => 0, Annotations,
      confirmPdfClose: entry => Confirm?.Invoke(entry) ?? DecisionPending?.Task ?? Task.FromResult(Decision), pickPdfSavePath: () => SavePicker?.Invoke() ?? Task.FromResult<string?>(SaveTarget), pickExportFolder: pickPdfFolder,
      flushPdfPreview: id => PreviewFlush?.Invoke(id) ?? Task.FromResult(true), optionsLayout: optionsLayout);
    public void Dispose() { Annotations.Dispose(); Broker.Dispose(); }
  }
}
