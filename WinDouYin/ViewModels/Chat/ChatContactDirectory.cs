using WinDouYin.Contracts;

namespace WinDouYin.ViewModels.Chat;

/// <summary>
/// 群成员资料的唯一入口：按 sec_uid 去重、跨会话保留、网络请求串行化。
/// 首屏、补洞、群成员页、已读头像都向这里取，避免同一批联系人并发打多份
/// <c>im/user/info</c>，也避免旧会话的请求回来覆盖新会话。
/// </summary>
internal sealed class ChatContactDirectory
{
    private readonly Dictionary<string, ImContact> _cache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _fetchGate = new(1, 1);
    private readonly object _cacheGate = new();

    public IReadOnlyDictionary<string, ImContact> Snapshot(IEnumerable<string> secUids)
    {
        var result = new Dictionary<string, ImContact>(StringComparer.Ordinal);
        lock (_cacheGate)
        {
            foreach (string sec in secUids)
            {
                if (sec.Length > 0 && _cache.TryGetValue(sec, out ImContact? contact))
                {
                    result[sec] = contact;
                }
            }
        }

        return result;
    }

    public void Clear()
    {
        lock (_cacheGate)
        {
            _cache.Clear();
        }
    }

    public void RememberCached(IReadOnlyDictionary<string, ImContact> contacts) => Remember(contacts);

    public async Task<IReadOnlyDictionary<string, ImContact>> EnsureAsync(
        IReadOnlyList<string> secUids,
        IDouyinFeed feed,
        CancellationToken ct,
        bool refresh = false)
    {
        string[] wanted = [.. secUids
            .Where(static sec => sec.Length > 0)
            .Distinct(StringComparer.Ordinal)];
        if (wanted.Length == 0)
        {
            return new Dictionary<string, ImContact>(StringComparer.Ordinal);
        }

        if (!refresh && Snapshot(wanted) is { Count: > 0 } warm && warm.Count == wanted.Length)
        {
            return warm;
        }

        await _fetchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            IReadOnlyDictionary<string, ImContact> known = Snapshot(wanted);
            string[] missing = refresh
                ? wanted
                : [.. wanted.Where(sec => !known.ContainsKey(sec))];

            if (missing.Length > 0)
            {
                IReadOnlyDictionary<string, ImContact> fromFeed = feed.ImCachedUsers(missing);
                RememberCached(fromFeed);
                missing = [.. missing.Where(sec => !fromFeed.ContainsKey(sec))];
            }

            const int BatchSize = 30;
            for (int offset = 0; offset < missing.Length; offset += BatchSize)
            {
                string[] batch = [.. missing.Skip(offset).Take(BatchSize)];
                try
                {
                    IReadOnlyDictionary<string, ImContact> fetched =
                        await feed.ImUsersAsync(batch, ct, refresh).ConfigureAwait(false);
                    RememberCached(fetched);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // 资料是增强项：这一批失败就先用缓存/首字顶着，不阻塞消息。
                }
            }

            return Snapshot(wanted);
        }
        finally
        {
            _fetchGate.Release();
        }
    }

    private void Remember(IReadOnlyDictionary<string, ImContact> contacts)
    {
        if (contacts.Count == 0)
        {
            return;
        }

        lock (_cacheGate)
        {
            foreach ((string sec, ImContact contact) in contacts)
            {
                if (sec.Length > 0)
                {
                    _cache[sec] = contact;
                }
            }
        }
    }
}
