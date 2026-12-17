using System;
using System.Collections.Concurrent;
using System.Text;

namespace WinDouYin.Service;

/// <summary>
/// 内存组成探针的自定义计数板：各层（列表、预载、播放句柄…）往这里报数，
/// 由 <see cref="MemoryHost"/> 周期性把整张表和一个 <c>probe:</c> 行一起落盘。
/// 长跑看内存斜率时，把「私有字节」和每一项并排看，哪一项同斜率，泄漏就在哪一层。
/// </summary>
internal static class MemoryProbe
{
    private static readonly ConcurrentDictionary<string, long> Values = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    public static void Set(string key, long value)
    {
        lock (Gate)
        {
            Values[key] = value;
        }
    }

    public static void Add(string key, long delta)
    {
        lock (Gate)
        {
            Values[key] = (Values.TryGetValue(key, out long current) ? current : 0) + delta;
        }
    }

    /// <summary>按 key 排序拼成一行 <c>k=v k=v</c>，方便两次采样直接对差。</summary>
    public static string Snapshot()
    {
        string[] keys;
        lock (Gate)
        {
            keys = new string[Values.Count];
            Values.Keys.CopyTo(keys, 0);
        }

        Array.Sort(keys, StringComparer.Ordinal);
        var sb = new StringBuilder(160);
        foreach (string key in keys)
        {
            if (sb.Length > 0)
            {
                sb.Append(' ');
            }

            sb.Append(key).Append('=').Append(Values[key]);
        }

        return sb.ToString();
    }
}
