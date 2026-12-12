using System.Text.Json;
using VibeOCR.App.Features.Recognition;
using VibeOCR.App.ViewModels;
using VibeOCR.App.Web;
using VibeOCR.App.Workbench;
using VibeOCR.Contracts.HttpV2;
using Xunit;

namespace VibeOCR.App.Tests;

public sealed class WorkbenchStateProjectionTests
{
  [Fact]
  public async Task DiagnosticsRefreshAndSettingsMatchTheWebFixture()
  {
    using JsonDocument fixture = JsonDocument.Parse(await File.ReadAllTextAsync(
      Path.Combine(AppContext.BaseDirectory, "fixtures", "host-workbench-state.json"),
      TestContext.Current.CancellationToken));
    var diagnostics = new DiagnosticsViewModel("test", new([]));
    diagnostics.UpdateSupervisor(new(SupervisorHealthState.Ready, "instance-1", ProtocolConstants.Version, null));
    var operations = new WorkbenchOperations();
    var worker = Worker(7, "idle", 0);
    bool unavailable = false;
    var owner = new WorkbenchSystemOwner(diagnostics, Path.GetTempPath(),
      new(static () => throw new InvalidOperationException()), new WindowsStructuredClipboardPlatform(),
      static () => throw new InvalidOperationException(), operations,
      _ => unavailable ? Task.FromException<ResidencyStatus>(new IOException("unavailable")) :
        Task.FromResult(new ResidencyStatus { Entries = (ResidencyEntry[])[worker] }));
    try
    {
      await AssertRefreshAsync("initial");
      worker = Worker(8, "busy", 2);
      await AssertRefreshAsync("refreshed");
      unavailable = true;
      await AssertRefreshAsync("refreshed");
      diagnostics.UpdateSupervisor(new(SupervisorHealthState.Ready, "instance-2", ProtocolConstants.Version, null));
      await AssertRefreshAsync("empty");

      var settings = new SettingsWorkbenchState(WorkbenchTheme.Dark, false, "settings.ready", null, true,
        PaddleIdleSeconds: 360, MineruIdleSeconds: 600, Workers: (ResidencyEntry[])[worker]);
      using JsonDocument legacy = JsonDocument.Parse(WorkbenchBridgeCodec.SerializeState(
        Guid.Empty, new(1, settings.Scope, WorkbenchStateChange.Replace, settings)));
      Assert.Equal(JsonValueKind.Null, legacy.RootElement.GetProperty("payload").GetProperty("state")
        .GetProperty("vlRegion").ValueKind);
      Assert.Equal(JsonValueKind.Null, legacy.RootElement.GetProperty("payload").GetProperty("state")
        .GetProperty("vlDocument").ValueKind);
      AssertMatchesFixture("settings", settings with
      {
        VlRegion = new("table", "vulkan", false, "ready", null, true, false, true, false),
        VlDocument = new("vulkan", false, "ready", null, true, false, true, false),
      });
    }
    finally
    {
      operations.Release();
    }

    async Task AssertRefreshAsync(string key)
    {
      WorkbenchState? state = await owner.ExecuteAsync(new RefreshDiagnosticsCommand(), TestContext.Current.CancellationToken);
      AssertMatchesFixture(key, Assert.IsType<DiagnosticsWorkbenchState>(state));
    }

    void AssertMatchesFixture(string key, WorkbenchState state)
    {
      string json = WorkbenchBridgeCodec.SerializeState(Guid.Empty, new(1, state.Scope, WorkbenchStateChange.Replace, state));
      using JsonDocument frame = JsonDocument.Parse(json);
      JsonElement actual = frame.RootElement.GetProperty("payload").GetProperty("state");
      Assert.True(JsonElement.DeepEquals(fixture.RootElement.GetProperty(key), actual), actual.GetRawText());
    }
  }

  private static ResidencyEntry Worker(int generation, string state, int leases) => new()
  {
    Pipeline = "PaddleOCR",
    Kind = ResidencyKind.Pinned,
    ActiveLeases = leases,
    Worker = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(new
    {
      owner = "PaddleOCR", generation, state, idle_seconds = 360, active_leases = leases,
    })),
  };
}
