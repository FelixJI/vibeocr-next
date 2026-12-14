using System.Text.Json;
using System.Text.Json.Nodes;
using Velopack.Sources;
using VibeOCR.App.Services;

namespace VibeOCR.App.Features.Update;

internal sealed record VelopackFeedEndpoint(
    Uri BaseUri,
    IFileDownloader Downloader,
    IReadOnlyList<VelopackPackageEndpoint>? PackageDownloadEndpoints = null,
    UpdateTransportOptions? TransportOptions = null)
{
    internal IReadOnlyList<VelopackPackageEndpoint> ResolvedPackageEndpoints =>
        PackageDownloadEndpoints is { Count: > 0 }
            ? PackageDownloadEndpoints
            : (VelopackPackageEndpoint[])[new VelopackPackageEndpoint(BaseUri, Downloader, IsPublicMirror: false)];

    public ResilientVelopackSource CreateSource() => new(
        this,
        ResolvedPackageEndpoints,
        TransportOptions
            ?? (Downloader as ResilientHttpFileDownloader)?.Options
            ?? UpdateTransportOptions.IsolatedDefault);
}

/// <summary>
/// 解析后的更新源：单选源对应的 feed + 用户可见目录。
/// 默认自动模式仅直连官方清单，仅对官方清单授权且携带 SHA-256 摘要的更新包
/// 启用公共镜像下载回退；显式直连、自定义源与旧配置文件源严格隔离。
/// </summary>
internal sealed record ResolvedUpdateFeeds(
    VelopackFeedEndpoint Feed,
    IReadOnlyList<UpdateSourceOption> Options,
    string DetectionEndpoint,
    string? Error = null)
{
    internal const string AutoId = "auto";
    internal const string DirectId = "direct";
    internal const string CustomId = "custom";
}

internal static class VelopackFeedFactory
{
    internal const string DirectBaseUrl =
        "https://github.com/FelixJI/vibeocr-next/releases/latest/download/";

    /// <summary>
    /// 默认自动模式下用于官方清单授权更新包下载回退的公共镜像前缀。
    /// 按顺序尝试，显式直连和自定义来源不使用这些前缀。
    /// </summary>
    internal static readonly IReadOnlyList<string> DefaultPublicMirrorPrefixes = (string[])
    [
        "https://gh-proxy.com/",
        "https://ghfast.top/",
    ];

    internal const string SelectedField = "selected";
    internal const string CustomField = "custom";
    internal const int MaximumUrlLength = 2048;

    /// <summary>
    /// 解析配置为当前更新源：显式 <c>update.selected</c>（auto/direct/custom）
    /// 优先；无显式选择时沿用旧 <c>update.sources</c> 数组语义（跳过无效项，
    /// 取第一个可用项并保持隔离）；全部不可用或无配置采用默认自动模式。
    /// </summary>
    public static ResolvedUpdateFeeds Resolve(string configFile)
    {
        UpdateSourceOption auto = AutoOption(selected: false);
        UpdateSourceOption direct = DirectOption(selected: false);
        if (!File.Exists(configFile))
        {
            return new(Auto(), (UpdateSourceOption[])[auto with { Selected = true }, direct], DirectBaseUrl);
        }
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(configFile));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new(Auto(), (UpdateSourceOption[])[auto with { Selected = true }, direct], DirectBaseUrl);
            }
            JsonElement update = document.RootElement.TryGetProperty(
                "update", out JsonElement node) && node.ValueKind == JsonValueKind.Object
                ? node
                : default;
            if (update.ValueKind != JsonValueKind.Object)
            {
                return new(Auto(), (UpdateSourceOption[])[auto with { Selected = true }, direct], DirectBaseUrl);
            }
            string? selected = update.TryGetProperty(SelectedField, out JsonElement selectedNode) &&
                selectedNode.ValueKind == JsonValueKind.String
                ? selectedNode.GetString()
                : null;
            if (selected == ResolvedUpdateFeeds.CustomId)
            {
                (VelopackFeedEndpoint? custom, UpdateSourceOption? option, string? detection) =
                    ReadCustomEntry(update);
                if (custom is not null && option is not null)
                {
                    return new(custom, (UpdateSourceOption[])[auto, direct, option], detection!);
                }
                // 显式选择自定义但配置无效：失败关闭回落官方直连并如实说明，
                // 不静默启用公共镜像；用户可在界面重新保存自定义源。
                return new(Direct(), (UpdateSourceOption[])[auto, direct with { Selected = true }], DirectBaseUrl,
                    "自定义更新源配置无效，当前使用官方直连；请重新保存自定义源。");
            }
            if (selected == ResolvedUpdateFeeds.DirectId)
            {
                return new(Direct(), (UpdateSourceOption[])[auto, direct with { Selected = true }], DirectBaseUrl);
            }
            if (selected == ResolvedUpdateFeeds.AutoId)
            {
                return new(Auto(), (UpdateSourceOption[])[auto with { Selected = true }, direct], DirectBaseUrl);
            }
            (VelopackFeedEndpoint? legacy, UpdateSourceOption? legacyOption, string? legacyDetection) =
                ReadFirstLegacyEntry(update);
            if (legacy is not null && legacyOption is not null)
            {
                return new(legacy, (UpdateSourceOption[])[auto, direct, legacyOption], legacyDetection!);
            }
            return new(Auto(), (UpdateSourceOption[])[auto with { Selected = true }, direct], DirectBaseUrl);
        }
        catch (Exception error) when (
            error is JsonException or IOException or UnauthorizedAccessException)
        {
            return new(Auto(), (UpdateSourceOption[])[auto with { Selected = true }, direct], DirectBaseUrl);
        }
    }

    /// <summary>旧 <c>update.sources</c> 数组读取（兼容既有部署）。</summary>
    public static IReadOnlyList<VelopackFeedEndpoint> FromSettings(string configFile)
    {
        if (!File.Exists(configFile))
        {
            return (VelopackFeedEndpoint[])[Direct()];
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(configFile));
            if (!document.RootElement.TryGetProperty("update", out JsonElement update) ||
                !update.TryGetProperty("sources", out JsonElement sources) ||
                sources.ValueKind != JsonValueKind.Array)
            {
                return (VelopackFeedEndpoint[])[Direct()];
            }

            var endpoints = new List<VelopackFeedEndpoint>();
            foreach (JsonElement source in sources.EnumerateArray())
            {
                if (source.ValueKind != JsonValueKind.Object ||
                    !source.TryGetProperty("kind", out JsonElement kindElement) ||
                    kindElement.ValueKind != JsonValueKind.String) continue;
                string? kind = kindElement.GetString();
                string? url = source.TryGetProperty("url", out JsonElement urlElement) &&
                    urlElement.ValueKind == JsonValueKind.String
                    ? urlElement.GetString()
                    : null;
                VelopackFeedEndpoint? endpoint = kind switch
                {
                    "direct" => Direct(),
                    "url_prefix" when CreateHttpUri(url) is { } prefix =>
                        Prefix(prefix),
                    "forward_proxy" when CreateHttpUri(url) is { } proxy =>
                        ForwardProxy(proxy),
                    _ => null,
                };
                if (endpoint is not null) endpoints.Add(endpoint);
            }
            return endpoints.Count > 0 ? endpoints : [Direct()];
        }
        catch (Exception error) when (
            error is JsonException or IOException or UnauthorizedAccessException)
        {
            return (VelopackFeedEndpoint[])[Direct()];
        }
    }

    /// <summary>
    /// 持久化更新源选择：只改 <c>update.selected</c>/<c>update.custom</c>
    /// 节点，保留配置中的其他字段（与 hotkeys 持久化同一策略）。
    /// </summary>
    public static void SaveSelection(string configFile, string sourceId, string? kind, string? url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        JsonObject root = ReadForUpdate(configFile);
        JsonObject update = root["update"] as JsonObject ?? [];
        if (sourceId is ResolvedUpdateFeeds.AutoId or ResolvedUpdateFeeds.DirectId)
        {
            update[SelectedField] = sourceId;
        }
        else if (sourceId == ResolvedUpdateFeeds.CustomId)
        {
            Uri? endpoint = ValidateCustomSource(kind, url);
            if (endpoint is null)
            {
                throw new InvalidDataException(
                    "自定义更新源无效：地址必须是 http/https 绝对 URL，不能包含用户名、查询串或片段，长度不超过 2048 字符。");
            }
            update[SelectedField] = ResolvedUpdateFeeds.CustomId;
            update[CustomField] = new JsonObject
            {
                ["kind"] = kind,
                ["url"] = endpoint.AbsoluteUri,
            };
        }
        else
        {
            throw new InvalidDataException($"未知更新源：{sourceId}。");
        }
        root["update"] = update;
        AtomicFile.WriteAllText(configFile, root.ToJsonString(WriteOptions));
    }

    /// <summary>
    /// 校验自定义源 URL 边界：绝对 http/https、无 userinfo/query/fragment、
    /// 长度受限；返回规范 URI，供检查与下载共用。
    /// </summary>
    internal static Uri? ValidateCustomSource(string? kind, string? url)
    {
        if (kind is not ("url_prefix" or "forward_proxy")) return null;
        if (string.IsNullOrWhiteSpace(url) || url.Length > MaximumUrlLength) return null;
        Uri? uri = CreateHttpUri(url);
        if (uri is null) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            return null;
        }
        return uri;
    }

    private static (VelopackFeedEndpoint? Feed, UpdateSourceOption? Option, string? Detection) ReadCustomEntry(
        JsonElement update)
    {
        if (!update.TryGetProperty(CustomField, out JsonElement custom) ||
            custom.ValueKind != JsonValueKind.Object ||
            !custom.TryGetProperty("kind", out JsonElement kindNode) ||
            kindNode.ValueKind != JsonValueKind.String ||
            kindNode.GetString() is not { } kind ||
            !custom.TryGetProperty("url", out JsonElement urlNode) ||
            urlNode.ValueKind != JsonValueKind.String ||
            urlNode.GetString() is not { } url)
        {
            return (null, null, null);
        }
        Uri? uri = ValidateCustomSource(kind, url);
        if (uri is null) return (null, null, null);
        VelopackFeedEndpoint endpoint = kind == "url_prefix" ? Prefix(uri) : ForwardProxy(uri);
        UpdateSourceOption option = new(
            ResolvedUpdateFeeds.CustomId,
            kind,
            kind == "url_prefix" ? "自定义镜像前缀" : "自定义正向代理",
            DisplayEndpoint(uri),
            Selected: true);
        return (endpoint, option, DetectionEndpoint(kind, uri));
    }

    private static (VelopackFeedEndpoint? Feed, UpdateSourceOption? Option, string? Detection) ReadFirstLegacyEntry(
        JsonElement update)
    {
        if (!update.TryGetProperty("sources", out JsonElement sources) ||
            sources.ValueKind != JsonValueKind.Array)
        {
            return (null, null, null);
        }
        foreach (JsonElement source in sources.EnumerateArray())
        {
            if (source.ValueKind != JsonValueKind.Object ||
                !source.TryGetProperty("kind", out JsonElement kindElement) ||
                kindElement.ValueKind != JsonValueKind.String) continue;
            string? kind = kindElement.GetString();
            string? url = source.TryGetProperty("url", out JsonElement urlElement) &&
                urlElement.ValueKind == JsonValueKind.String
                ? urlElement.GetString()
                : null;
            switch (kind)
            {
                case "direct":
                    return (Direct(), new UpdateSourceOption(
                        "source-0", "direct", "配置文件官方直连", DirectBaseUrl, true),
                        DirectBaseUrl);
                case "url_prefix" when CreateHttpUri(url) is { } prefix:
                    return (Prefix(prefix), new UpdateSourceOption(
                        "source-0", "url_prefix", "配置文件镜像前缀", DisplayEndpoint(prefix), true),
                        DetectionEndpoint("url_prefix", prefix));
                case "forward_proxy" when CreateHttpUri(url) is { } proxy:
                    return (ForwardProxy(proxy), new UpdateSourceOption(
                        "source-0", "forward_proxy", "配置文件正向代理", DisplayEndpoint(proxy), true),
                        DetectionEndpoint("forward_proxy", proxy));
            }
        }
        return (null, null, null);
    }

    /// <summary>当前源的实际检测地址：前缀拼接官方 Release 路径（脱敏），
    /// 代理与默认自动模式保持官方直连地址。</summary>
    private static string DetectionEndpoint(string kind, Uri uri) => kind == "url_prefix"
        ? $"{DisplayEndpoint(uri).TrimEnd('/')}/{DirectBaseUrl}"
        : DirectBaseUrl;

    /// <summary>端点的脱敏展示：仅 scheme/host/port/path；凭据、查询串与
    /// 片段永不进入桥接投影（transport 仍使用原始 URL，行为不变）。</summary>
    internal static string DisplayEndpoint(Uri uri) => new UriBuilder(uri)
    {
        UserName = string.Empty,
        Password = string.Empty,
        Query = string.Empty,
        Fragment = string.Empty,
    }.Uri.AbsoluteUri;

    private static JsonObject ReadForUpdate(string configFile)
    {
        if (!File.Exists(configFile)) return [];
        try
        {
            JsonNode? parsed = JsonNode.Parse(File.ReadAllText(configFile));
            return parsed as JsonObject ?? throw new JsonException(
                "更新源配置文件根必须是 JSON 对象。");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException(
                "更新源配置文件无法解析，请检查后重试。", error);
        }
    }

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private static UpdateSourceOption AutoOption(bool selected) => new(
        ResolvedUpdateFeeds.AutoId,
        "auto",
        "自动回退（官方直连校验，下载失败自动切换镜像）",
        DirectBaseUrl,
        selected);

    private static UpdateSourceOption DirectOption(bool selected) => new(
        ResolvedUpdateFeeds.DirectId,
        "direct",
        "官方直连（GitHub）",
        DirectBaseUrl,
        selected);

    /// <summary>
    /// 默认自动模式：官方直连获取权威清单（不默认信任第三方 feed），
    /// 更新包下载优先官方直连并在失败时串行回退至验证可用的公共镜像。
    /// </summary>
    internal static VelopackFeedEndpoint Auto(UpdateTransportOptions? options = null)
    {
        UpdateTransportOptions effectiveOptions = options ?? UpdateTransportOptions.OfficialDefault;
        var downloader = new ResilientHttpFileDownloader(effectiveOptions);
        var directUri = new Uri(DirectBaseUrl);
        var packageEndpoints = new List<VelopackPackageEndpoint>(1 + DefaultPublicMirrorPrefixes.Count)
        {
            new(directUri, downloader, IsPublicMirror: false),
        };
        foreach (string prefix in DefaultPublicMirrorPrefixes)
        {
            packageEndpoints.Add(new VelopackPackageEndpoint(
                new Uri($"{prefix.TrimEnd('/')}/{DirectBaseUrl}"),
                downloader,
                IsPublicMirror: true));
        }
        return new VelopackFeedEndpoint(directUri, downloader, packageEndpoints, effectiveOptions);
    }

    internal static VelopackFeedEndpoint Direct(UpdateTransportOptions? options = null)
    {
        UpdateTransportOptions effectiveOptions = options ?? UpdateTransportOptions.OfficialDefault;
        return new(
            new Uri(DirectBaseUrl),
            new ResilientHttpFileDownloader(effectiveOptions),
            PackageDownloadEndpoints: null,
            TransportOptions: effectiveOptions);
    }

    internal static VelopackFeedEndpoint Prefix(Uri prefix, UpdateTransportOptions? options = null)
    {
        UpdateTransportOptions effectiveOptions = options ?? UpdateTransportOptions.IsolatedDefault;
        return new(
            new Uri($"{prefix.AbsoluteUri.TrimEnd('/')}/{DirectBaseUrl}"),
            new ResilientHttpFileDownloader(effectiveOptions),
            PackageDownloadEndpoints: null,
            TransportOptions: effectiveOptions);
    }

    internal static VelopackFeedEndpoint ForwardProxy(Uri proxy, UpdateTransportOptions? options = null)
    {
        UpdateTransportOptions effectiveOptions = options ?? UpdateTransportOptions.IsolatedDefault;
        return new(
            new Uri(DirectBaseUrl),
            new ProxyFileDownloader(proxy, options: effectiveOptions),
            PackageDownloadEndpoints: null,
            TransportOptions: effectiveOptions);
    }

    private static Uri? CreateHttpUri(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumUrlLength) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)) return null;
        return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? uri
            : null;
    }
}
