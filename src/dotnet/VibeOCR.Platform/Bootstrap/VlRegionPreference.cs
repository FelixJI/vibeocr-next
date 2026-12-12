using System.Text.Json;
using VibeOCR.Contracts.HttpV2;

namespace VibeOCR.Platform.Bootstrap;

public sealed record VlRegionPreference(string Task = "text", string Device = "cpu")
{
    public const string TaskKey = "vl_task";
    public const string DeviceKey = "vl_device";
    public const string VulkanUnavailableMessage = "当前运行环境未检测到 Vulkan0，请在设置中为 VL 区域识别选择 CPU。";

    public static VlRegionPreference Read(SettingsSnapshot snapshot) => new(
        ReadValue(snapshot.Extra, TaskKey, "text"),
        ReadValue(snapshot.Extra, DeviceKey, "cpu"));

    public string? ValidationError(RecognitionModeOption mode)
    {
        if (Task is not ("text" or "table" or "formula") || Device is not ("cpu" or "vulkan"))
            return "VL 区域类型或设备无效，请在设置中重新选择。";
        if (Device == "vulkan" && !SupportsVulkan(mode))
            return VulkanUnavailableMessage;
        return null;
    }

    public static bool SupportsVulkan(RecognitionModeOption mode) =>
        mode.SupportedOptions.Contains(DeviceKey, StringComparer.Ordinal);

    public IReadOnlyDictionary<string, JsonElement> ToWire() =>
        new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            [TaskKey] = JsonSerializer.SerializeToElement(Task),
            [DeviceKey] = JsonSerializer.SerializeToElement(Device),
        };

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
