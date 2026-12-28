using WinDouYin.Contracts;

namespace WinDouYin.Service;

/// <summary>
/// 资源获取模式路由：插件可选实现 <see cref="IResourceService"/> 并按资源类型声明
/// HostDirect（宿主直连，默认）或 PluginControlled（宿主把请求交给插件 OpenAsync）。
/// 插件返回 null / 抛异常时宿主回退直连，不把资源加载卡死。
/// </summary>
internal static class ResourceFetcher
{
    public static bool IsPluginControlled(ResourceKind kind)
    {
        if (!Douyin.Attached || Douyin.Feed is not IResourceService service)
        {
            return false;
        }

        try
        {
            return service.ModeFor(kind) == ResourceFetchMode.PluginControlled;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<byte[]?> TryGetBytesAsync(ResourceKind kind, string url, CancellationToken ct = default)
    {
        if (!IsPluginControlled(kind))
        {
            return null;
        }

        try
        {
            ResourceResponse? response = await ((IResourceService)Douyin.Feed)
                .OpenAsync(new ResourceRequest(kind, url), ct)
                .ConfigureAwait(false);
            if (response?.Content is null)
            {
                return null;
            }

            await using Stream stream = response.Content;
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
            return buffer.ToArray();
        }
        catch
        {
            return null;
        }
    }

    public static async Task<ResourceResponse?> TryOpenAsync(
        ResourceKind kind, string url, long? from = null, long? to = null, CancellationToken ct = default)
    {
        if (!IsPluginControlled(kind))
        {
            return null;
        }

        try
        {
            return await ((IResourceService)Douyin.Feed)
                .OpenAsync(new ResourceRequest(kind, url, RangeFrom: from, RangeTo: to), ct)
                .ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }
}
