using System.Text.Json;
using VibeOCR.Contracts.HttpV2;

namespace VibeOCR.Platform.Bootstrap;

public sealed record VlRegionPreference(string Task = "text", string Device = "cpu")
{
    public string Source { get; init; } = "default";
    public string LayoutDevice { get; init; } = "auto";
    public const string TaskKey = "vl_task";
    public const string DeviceKey = "vl_device";
    public const string VulkanUnavailableMessage = "当前运行环境未检测到 Vulkan0，请在设置中为 VL 区域识别选择 CPU。";

    public static VlRegionPreference Read(SettingsSnapshot snapshot) => new(
        ReadValue(snapshot.Extra, TaskKey, "text"),
        ReadValue(snapshot.Extra, DeviceKey, "cpu"));

    public string? ValidationError(RecognitionModeOption mode)
    {
        if (mode.Id == RecognitionModeCatalog.VlRegionModeId && Task is not ("text" or "table" or "formula"))
            return "VL 区域类型无效，请在设置中重新选择。";
        if (Device is not ("cpu" or "vulkan"))
            return "VL 计算设备无效，请在设置中重新选择。";
        if (Device == "vulkan" && !SupportsVulkan(mode))
            return mode.Id == RecognitionModeCatalog.VlDocumentModeId
                ? "当前运行环境未检测到 Vulkan0，请在设置中为 VL 文档识别选择 CPU。"
                : VulkanUnavailableMessage;
        return null;
    }

    public static bool SupportsVulkan(RecognitionModeOption mode) =>
        mode.VlVulkanAvailable;

    public IReadOnlyDictionary<string, JsonElement> ToWire() =>
        new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            [TaskKey] = JsonSerializer.SerializeToElement(Task),
            [DeviceKey] = JsonSerializer.SerializeToElement(Device),
        };

    public IReadOnlyDictionary<string, JsonElement> ToWire(RecognitionModeOption mode) =>
        mode.Id == RecognitionModeCatalog.VlDocumentModeId
            ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    [DeviceKey] = JsonSerializer.SerializeToElement(Device),
                    ["vl_source"] = JsonSerializer.SerializeToElement(Source),
                    ["layout_device"] = JsonSerializer.SerializeToElement(LayoutDevice),
                }
            : ToWire();

    public SettingsSnapshot Apply(SettingsSnapshot current)
    {
        var extra = new Dictionary<string, JsonElement>(current.Extra, StringComparer.Ordinal);
        foreach (var (key, value) in ToWire()) extra[key] = value;
        return current with { Extra = extra };
    }

    private static string ReadValue(
        IDictionary<string, JsonElement> extra, string key, string defaultValue) =>
        !extra.TryGetValue(key, out JsonElement value) ? defaultValue
            : value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
