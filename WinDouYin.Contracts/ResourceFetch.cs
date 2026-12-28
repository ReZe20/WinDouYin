namespace WinDouYin.Contracts;

/// <summary>需要宿主/插件获取的资源类别。</summary>
public enum ResourceKind
{
    Image,
    Sticker,
    Cover,
    PreviewSheet,
    VideoStream,
}

/// <summary>资源获取模式：宿主直连（默认）或插件控制（宿主把请求交给插件）。</summary>
public enum ResourceFetchMode
{
    HostDirect,
    PluginControlled,
}

public sealed record ResourceRequest(
    ResourceKind Kind,
    string Url,
    IReadOnlyDictionary<string, string>? Headers = null,
    long? RangeFrom = null,
    long? RangeTo = null);

public sealed record ResourceResponse(
    Stream Content,
    string ContentType = "",
    long? TotalLength = null,
    long? ContentLength = null,
    string? ContentRange = null);

/// <summary>
/// 可选能力：资源获取模式由插件选择。不实现或 ModeFor 返回 HostDirect → 宿主照旧直连；
/// 返回 PluginControlled → 宿主把请求交给 OpenAsync，消费插件给的流（返回 null/抛异常时宿主回退直连）。
/// </summary>
public interface IResourceService
{
    ResourceFetchMode ModeFor(ResourceKind kind);

    Task<ResourceResponse?> OpenAsync(ResourceRequest request, CancellationToken ct = default);
}
