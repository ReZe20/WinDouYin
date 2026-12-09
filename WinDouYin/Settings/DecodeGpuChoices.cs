using System;
using System.Collections.Generic;
#if !HAS_UNO
using Vortice.DXGI;
#endif

namespace WinDouYin;

/// <summary>解码显卡的一项；Tag 为 DXGI 的 vendor:device，Auto 表示系统默认。</summary>
public sealed record DecodeGpuChoice(string Tag, string? TitleKey, string? Name)
{
    /// <summary>显示名延迟到界面绑定时再取，避免设置 VM 构造时抢资源装载。</summary>
    public string DisplayName => TitleKey is null
        ? (Name ?? Tag)
        : Strings.Get(TitleKey);
}

/// <summary>
/// 自研 native 播放核解码/渲染使用的显卡选择。首项是 Auto（系统默认适配器），
/// 后面按 DXGI 枚举顺序摆出硬件适配器；软件渲染器（Basic Render Driver）不作为可选项。
/// 选择值通过 <c>WDY_DECODE_ADAPTER</c> 传给 Rust 播放核，修改后新打开的视频生效。
/// </summary>
public static class DecodeGpuChoices
{
    public const string AutoTag = "Auto";

    private static IReadOnlyList<DecodeGpuChoice>? _choices;
    private static string _currentTag = AutoTag;

    /// <summary>当前设置值；由 AppSettingsViewModel 在装载/改动时同步过来。</summary>
    public static string CurrentTag
    {
        get => _currentTag;
        set => _currentTag = Normalize(value);
    }

    /// <summary>下拉数据源；枚举失败时至少保留 Auto。</summary>
    public static IReadOnlyList<DecodeGpuChoice> Choices => _choices ??= BuildChoices();

    public static DecodeGpuChoice Find(string? tag)
    {
        string normalized = Normalize(tag);
        foreach (DecodeGpuChoice choice in Choices)
        {
            if (string.Equals(choice.Tag, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return choice;
            }
        }

        return Choices[0];
    }

    /// <summary>认不出来的旧值/已拔掉的显卡一律收敛回 Auto。</summary>
    public static string Normalize(string? tag)
    {
        string want = (tag ?? string.Empty).Trim();
        if (want.Length == 0
            || string.Equals(want, AutoTag, StringComparison.OrdinalIgnoreCase))
        {
            return AutoTag;
        }

        foreach (DecodeGpuChoice choice in Choices)
        {
            if (string.Equals(choice.Tag, want, StringComparison.OrdinalIgnoreCase))
            {
                return choice.Tag;
            }
        }

        return AutoTag;
    }

    /// <summary>给 Rust 播放核的 adapter 参数；Auto 返回空串，表示让 D3D11 用默认适配器。</summary>
    public static string AdapterArgument
    {
        get
        {
            string normalized = Normalize(_currentTag);
            return normalized == AutoTag ? string.Empty : normalized;
        }
    }

    /// <summary>把设置落到 Rust 播放核读取的环境变量；Auto 清掉覆盖。</summary>
    public static void ApplyEnvironment(string? tag)
    {
        string normalized = Normalize(tag);
        Environment.SetEnvironmentVariable(
            "WDY_DECODE_ADAPTER",
            normalized == AutoTag ? null : normalized);
    }

    private static IReadOnlyList<DecodeGpuChoice> BuildChoices()
    {
        var choices = new List<DecodeGpuChoice>
        {
            new(AutoTag, "Settings_DecodeGpuAuto/Text", null),
        };

#if !HAS_UNO
        try
        {
            using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (uint index = 0; ; index++)
            {
                if (factory.EnumAdapters1(index, out IDXGIAdapter1? adapter).Failure
                    || adapter is null)
                {
                    break;
                }

                using (adapter)
                {
                    AdapterDescription1 desc = adapter.Description1;
                    if ((desc.Flags & AdapterFlags.Software) != 0)
                    {
                        continue;
                    }

                    string tag = $"{desc.VendorId:x4}:{desc.DeviceId:x4}";
                    if (!seen.Add(tag))
                    {
                        continue;
                    }

                    string name = (desc.Description ?? string.Empty).Trim();
                    if (name.Length == 0)
                    {
                        name = tag;
                    }

                    choices.Add(new(tag, null, $"{name} ({tag})"));
                }
            }
        }
        catch
        {
            // 枚举失败按只有 Auto 处理；播放主体不受影响。
        }
#endif

        return choices;
    }
}
