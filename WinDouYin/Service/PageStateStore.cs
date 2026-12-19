using WinDouYin.Memory;

namespace WinDouYin.Service;

/// <summary>
/// 详情页的「旁路状态」缓存：页面实例被 Frame 的页面池淘汰之后，回退重建时先把上一趟的数据接上，
/// 免得整页重取。
///
/// 只收**纯数据快照**（列表的原始卡片、游标、页签、曲目这类），行 VM / ImageSource / 控件一律不进——
/// XAML 对象只能在 UI 线程释放，而这里要允许后台线程淘汰，不收 XAML 对象就不必走 RequiresUiThread 那套。
///
/// 记账口径照评论快照：Put 时 <see cref="MemoryGovernor.Charge"/>（记在 Page 区，重建成本最高的一档），
/// 认领/淘汰时 Release；<see cref="MemoryHost"/> 每十秒叫一发 <see cref="TrimAll"/>，
/// 换号叫 <see cref="BumpEpoch"/>。上限按档位给（8/24/48MB），水位 high 减半、severe 归零；
/// 条目另有十分钟保鲜期（音频直链、列表游标都会过期，过期的不能拿来充数）。
/// </summary>
internal static class PageStateStore
{
    private const long Mb = 1024 * 1024;

    /// <summary>保鲜期：超过就当过期。音频直链与分页游标都只有效一阵。</summary>
    private const long TtlMs = 10 * 60 * 1000;

    private sealed record Entry(object State, long Bytes, long StampMs);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);
    private static long _bytes;
    private static int _epoch;

    public static int Epoch => Volatile.Read(ref _epoch);

    /// <summary>
    /// 命中即取走：接手的页面自己会在离场时重新 Put，两处各持一份就是双份内存。
    /// 过期条目顺手丢掉。
    /// </summary>
    public static bool TryTake<T>(string key, out T state) where T : class
    {
        lock (Gate)
        {
            if (!Entries.TryGetValue(key, out Entry? entry))
            {
                state = null!;
                return false;
            }

            RemoveLocked(key, entry);
            if (entry.State is T typed && Environment.TickCount64 - entry.StampMs <= TtlMs)
            {
                state = typed;
                return true;
            }

            state = null!;
            return false;
        }
    }

    /// <summary>收一份快照。同一键后写覆盖先写；超上限当场按最久未用淘汰。</summary>
    public static void Put(string key, object state, long bytes)
    {
        if (key.Length == 0 || bytes <= 0)
        {
            return;
        }

        long cap = CapBytes();
        if (cap <= 0 || bytes > cap / 2)
        {
            // 严重档不再往里塞；单套超半仓的不收（与评论快照同一取舍，免得一套挤掉全部）。
            return;
        }

        lock (Gate)
        {
            if (Entries.TryGetValue(key, out Entry? old))
            {
                RemoveLocked(key, old);
            }

            Entries[key] = new Entry(state, bytes, Environment.TickCount64);
            _bytes += bytes;
            MemoryGovernor.Charge(MemoryZone.Page, bytes);
            TrimLocked(cap);
        }
    }

    /// <summary>档位/水位/保鲜的统一收敛点：<see cref="MemoryHost"/> 十秒一拍、换档、严重档各叫一次。</summary>
    public static void TrimAll()
    {
        lock (Gate)
        {
            TrimLocked(CapBytes());
        }
    }

    /// <summary>换号 / 退出登录：代次 +1，上一个号的状态整代作废。</summary>
    public static void BumpEpoch()
    {
        Interlocked.Increment(ref _epoch);
        lock (Gate)
        {
            TrimLocked(0);
        }
    }

    /// <summary>日志用的一行摘要（不遍历内容，只报账）。</summary>
    public static string Describe()
    {
        lock (Gate)
        {
            return $"{_bytes / Mb}MB/{Entries.Count}套";
        }
    }

    private static long CapBytes()
    {
        MemoryBudget budget = MemoryGovernor.Budget;
        long cap = budget.TotalBytes <= MemoryBudget.Low.TotalBytes ? 8 * Mb
            : budget.TotalBytes >= MemoryBudget.High.TotalBytes ? 48 * Mb
            : 24 * Mb;

        if (MemoryGovernor.Severe)
        {
            return 0;
        }

        return MemoryGovernor.UnderPressure ? cap / 2 : cap;
    }

    private static void TrimLocked(long cap)
    {
        if (Entries.Count == 0)
        {
            return;
        }

        long now = Environment.TickCount64;
        List<string>? expired = null;
        foreach ((string key, Entry entry) in Entries)
        {
            if (now - entry.StampMs > TtlMs)
            {
                (expired ??= []).Add(key);
            }
        }

        if (expired is not null)
        {
            foreach (string key in expired)
            {
                RemoveLocked(key, Entries[key]);
            }
        }

        while (_bytes > cap && Entries.Count > 0)
        {
            string? oldestKey = null;
            long oldestStamp = long.MaxValue;
            foreach ((string key, Entry entry) in Entries)
            {
                if (entry.StampMs >= oldestStamp)
                {
                    continue;
                }

                oldestStamp = entry.StampMs;
                oldestKey = key;
            }

            if (oldestKey is null)
            {
                break;
            }

            RemoveLocked(oldestKey, Entries[oldestKey]);
        }
    }

    private static void RemoveLocked(string key, Entry entry)
    {
        if (!Entries.Remove(key))
        {
            return;
        }

        _bytes -= entry.Bytes;
        MemoryGovernor.Release(MemoryZone.Page, entry.Bytes);
    }
}
