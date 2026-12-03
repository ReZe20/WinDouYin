using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
#if !HAS_UNO
using Microsoft.Win32;
using Vortice.DXGI;
#endif

namespace WinDouYin;

/// <summary>
/// 视频超分档的一项。<c>Tag</c> 落进 settings.json，<c>TitleKey</c> 指 resw；
/// 与 <see cref="QualityFallback"/> / <see cref="PlaylistEdgeMode"/> 同一套写法。
/// </summary>
public sealed record VideoSuperResolutionMode(string Tag, string TitleKey)
{
    /// <summary>界面显示名：每次取值都按当前显示语言从 resw 解析。</summary>
    public string DisplayName => Strings.Get(TitleKey);
}

/// <summary>VSR 输出倍率的一项；<c>Auto</c> 由窗口稳定后的画口尺寸决定 1.5×/2×。</summary>
public sealed record VideoSuperResolutionScale(string Tag, string TitleKey)
{
    public string DisplayName => Strings.Get(TitleKey);
}

/// <summary>
/// 视频超分的唯一事实源（设置 → 播放与缓存）。
///
/// 两条实际可用的路：
/// <list type="bullet">
/// <item><c>Nvidia</c>：mpv 的 <c>d3d11vpp=scaling-mode=nvidia</c>，由 NVIDIA 驱动做 RTX VSR；
/// 只在 RTX 显卡上启用，要求硬解（当前 mpv 后端恒 d3d11va），并且驱动里要先开启
/// 「RTX 视频增强 → 超分辨率」；驱动没开时自动回退 FSR 1.0。</item>
/// <item><c>Intel</c>：mpv 的 <c>d3d11vpp=scaling-mode=intel</c>，由 Intel 驱动做 Intel VSR；
/// 只在 Intel Arc 系显卡上启用。</item>
/// <item><c>Shader</c>：mpv 的 <c>glsl-shaders</c> 挂 FSR 1.0（AMD FidelityFX EASU+RCAS，MIT），
/// 任何支持 mpv GPU 渲染的显卡都能跑。</item>
/// <item><c>Anime4K</c>：mpv 的 <c>glsl-shaders</c> 挂 Anime4K Restore + Upscale 链（MIT），动画向。</item>
/// </list>
/// <c>Auto</c> 优先 NVIDIA RTX，其次 Intel Arc，最后走 FSR；<c>Off</c> 不挂任何东西。
/// </summary>
public static class VideoSuperResolutions
{
    public const string OffTag = "Off";
    public const string AutoTag = "Auto";
    public const string ShaderTag = "Shader";
    public const string Anime4KTag = "Anime4K";
    public const string Anime4KEfficiencyTag = "Anime4K-Efficiency";
    public const string Anime4KQualityTag = "Anime4K-Quality";
    public const string NvidiaTag = "Nvidia";
    public const string IntelTag = "Intel";

    public const string ScaleAutoTag = "Auto";
    public const string Scale15Tag = "1.5";
    public const string Scale2Tag = "2";

    /// <summary>出厂默认：保持加这枚设置之前的播放行为。</summary>
    public const string DefaultTag = OffTag;
    public const string DefaultScaleTag = ScaleAutoTag;

    private static readonly string ShaderRoot =
        Path.Combine(AppContext.BaseDirectory, "Assets", "Shaders");

    // 两套 Anime4K 链，对应 PiliPlus 的「效率 / 画质」：
    // 效率用 S 尺寸，画质用 VL 尺寸；都走 Clamp → Restore → Upscale → AutoDownscalePre。
    private static readonly string[] Anime4KEfficiencyPaths =
    [
        Path.Combine(ShaderRoot, "Anime4K", "Anime4K_Clamp_Highlights.glsl"),
        Path.Combine(ShaderRoot, "Anime4K", "Anime4K_Restore_CNN_S.glsl"),
        Path.Combine(ShaderRoot, "Anime4K", "Anime4K_Upscale_CNN_x2_S.glsl"),
        Path.Combine(ShaderRoot, "Anime4K", "Anime4K_AutoDownscalePre_x2.glsl"),
    ];

    private static readonly string[] Anime4KQualityPaths =
    [
        Path.Combine(ShaderRoot, "Anime4K", "Anime4K_Clamp_Highlights.glsl"),
        Path.Combine(ShaderRoot, "Anime4K", "Anime4K_Restore_CNN_VL.glsl"),
        Path.Combine(ShaderRoot, "Anime4K", "Anime4K_Upscale_CNN_x2_VL.glsl"),
        Path.Combine(ShaderRoot, "Anime4K", "Anime4K_AutoDownscalePre_x2.glsl"),
        Path.Combine(ShaderRoot, "Anime4K", "Anime4K_AutoDownscalePre_x4.glsl"),
    ];

    // 顺序即设置页下拉里的顺序（Anime4K 的两个子档直接作为两项摆在列表里）
    public static readonly IReadOnlyList<VideoSuperResolutionMode> Choices =
    [
        new(OffTag, "Settings_VideoSuperResolutionOff/Text"),
        new(AutoTag, "Settings_VideoSuperResolutionAuto/Text"),
        new(ShaderTag, "Settings_VideoSuperResolutionShader/Text"),
        new(Anime4KEfficiencyTag, "Settings_VideoSuperResolutionAnime4KEfficiency/Text"),
        new(Anime4KQualityTag, "Settings_VideoSuperResolutionAnime4KQuality/Text"),
        new(NvidiaTag, "Settings_VideoSuperResolutionNvidia/Text"),
        new(IntelTag, "Settings_VideoSuperResolutionIntel/Text"),
    ];

    private static bool? _hasNvidiaRtx;
    private static bool? _hasIntelVsr;
    private static string? _gpuName;

    /// <summary>当前舞台要用的档；由 AppSettingsViewModel 在加载/改动设置时写入。</summary>
    public static string CurrentPlaybackTag { get; set; } = DefaultTag;

    /// <summary>当前 VSR 倍率档；Auto 跟随窗口尺寸，1.5/2 固定。</summary>
    public static string CurrentScaleTag { get; set; } = DefaultScaleTag;

    public static readonly IReadOnlyList<VideoSuperResolutionScale> ScaleChoices =
    [
        new(ScaleAutoTag, "Settings_VideoSuperResolutionScaleAuto/Text"),
        new(Scale15Tag, "Settings_VideoSuperResolutionScale15/Text"),
        new(Scale2Tag, "Settings_VideoSuperResolutionScale2/Text"),
    ];

    /// <summary>检测到的显卡名（找不到时为空串，只用于日志/诊断）。</summary>
    public static string GpuName => _gpuName ??= DetectGpuName();

    /// <summary>是否有 NVIDIA RTX 显卡（RTX VSR 的硬门槛）。</summary>
    public static bool HasNvidiaRtx => _hasNvidiaRtx ??= HasAdapter(IsNvidiaRtx);

    /// <summary>是否有 Intel Arc 系显卡（Intel VSR 的硬门槛）。</summary>
    public static bool HasIntelVsr => _hasIntelVsr ??= HasAdapter(IsIntelVsr);

    /// <summary>
    /// NVIDIA 驱动里「RTX 视频增强 → 超分辨率」的全局开关/质量档。
    /// 驱动把它写在显示适配器的注册表镜像里：<c>0</c>=关闭，<c>1..4</c>=手动质量，<c>5</c>=自动。
    /// 只在 Windows 档读取；找不到 NVIDIA 适配器键时返回 false。
    /// </summary>
    public static bool TryGetNvidiaDriverSuperResolution(out int value)
    {
        value = 0;
#if HAS_UNO
        return false;
#else
        try
        {
            const string classPath =
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using RegistryKey? classKey = Registry.LocalMachine.OpenSubKey(classPath);
            if (classKey is null)
            {
                return false;
            }

            bool found = false;
            foreach (string subKeyName in classKey.GetSubKeyNames())
            {
                using RegistryKey? key = classKey.OpenSubKey(subKeyName);
                if (key?.GetValue("DriverDesc") is not string description
                    || !description.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                object? raw = key.GetValue("_User_Global_VAL_SuperResolution");
                int candidate = raw switch
                {
                    int i => i,
                    uint u => unchecked((int)u),
                    long l => unchecked((int)l),
                    _ => -1,
                };
                if (candidate < 0)
                {
                    continue;
                }

                found = true;
                value = candidate;
                // 多适配器时只要有一枚非 0（开启），就按开启处理。
                if (candidate != 0)
                {
                    return true;
                }
            }

            return found;
        }
        catch
        {
            value = 0;
            return false;
        }
#endif
    }

    /// <summary>NVIDIA 驱动里的超分是否已开启；没有驱动设置时按未开启处理。</summary>
    public static bool IsNvidiaDriverSuperResolutionEnabled =>
        TryGetNvidiaDriverSuperResolution(out int value) && value != 0;

    /// <summary>FSR 1.0 着色器绝对路径。</summary>
    public static string ShaderPath => Path.Combine(ShaderRoot, "FSR.glsl");

    /// <summary>Anime4K 两档的绝对路径（顺序固定：Clamp → Restore → Upscale → AutoDownscalePre）。</summary>
    public static IReadOnlyList<string> Anime4KShaderPaths(string tag) => Normalize(tag) switch
    {
        Anime4KQualityTag => Anime4KQualityPaths,
        _ => Anime4KEfficiencyPaths,
    };

    /// <summary>
    /// 下拉数据源：只摆当前显卡真正能跑的路。Anime4K/FSR 总是可选项，
    /// NVIDIA/Intel 档只在检测到对应厂商时出现。
    /// </summary>
    public static IReadOnlyList<VideoSuperResolutionMode> ChoicesForGpu()
    {
        var choices = new List<VideoSuperResolutionMode>();
        foreach (VideoSuperResolutionMode choice in Choices)
        {
            if (choice.Tag == NvidiaTag && !HasNvidiaRtx)
            {
                continue;
            }

            if (choice.Tag == IntelTag && !HasIntelVsr)
            {
                continue;
            }

            choices.Add(choice);
        }

        return choices;
    }

    /// <summary>认不出来的值（旧档、手改的 json、硬件不支持却写了厂商档）收敛成可执行档。</summary>
    public static string Normalize(string? tag)
    {
        string want = (tag ?? string.Empty).Trim();
        if (want == OffTag || want == AutoTag || want == ShaderTag
            || want == Anime4KEfficiencyTag || want == Anime4KQualityTag)
        {
            return want;
        }

        // 旧版本只存了一个 Anime4K；默认落到效率档，保留旧语义也不至于一上来就挂 VL。
        if (want == Anime4KTag)
        {
            return Anime4KEfficiencyTag;
        }

        if (want == NvidiaTag)
        {
            return HasNvidiaRtx ? NvidiaTag : AutoTag;
        }

        if (want == IntelTag)
        {
            return HasIntelVsr ? IntelTag : AutoTag;
        }

        return DefaultTag;
    }

    /// <summary>把 Auto 落成实际要执行的那一档；NVIDIA 驱动超分没开时回退 FSR。</summary>
    public static string Resolve(string? tag) => Normalize(tag) switch
    {
        AutoTag => HasNvidiaRtx
            ? (IsNvidiaDriverSuperResolutionEnabled ? NvidiaTag : ShaderTag)
            : HasIntelVsr ? IntelTag : ShaderTag,
        NvidiaTag when !IsNvidiaDriverSuperResolutionEnabled => ShaderTag,
        string mode => mode,
        _ => OffTag,
    };

    /// <summary>某一档实际要挂的 GLSL 文件列表；VSR/Off 返回空。</summary>
    public static IReadOnlyList<string> ShaderPathsFor(string? tag) => Resolve(tag) switch
    {
        ShaderTag => [ShaderPath],
        Anime4KEfficiencyTag => Anime4KEfficiencyPaths,
        Anime4KQualityTag => Anime4KQualityPaths,
        _ => [],
    };

    /// <summary>下拉框选中项：Tag 与界面对象互转，脏值一律回默认档。</summary>
    public static VideoSuperResolutionMode Find(string? tag)
    {
        string normalized = Normalize(tag);
        foreach (VideoSuperResolutionMode mode in Choices)
        {
            if (string.Equals(mode.Tag, normalized, StringComparison.Ordinal))
            {
                return mode;
            }
        }

        return Choices[0];
    }

    public static string NormalizeScale(string? tag)
    {
        string want = (tag ?? string.Empty).Trim();
        if (want == ScaleAutoTag)
        {
            return ScaleAutoTag;
        }

        if (float.TryParse(want, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
        {
            value = Math.Clamp(value, 1.5f, 2f);
            // 下拉框的 Tag 是 "1.5"/"2"，旧滑块会留下 "1.50"/"2.0"；不归一的话
            // FindScale 会把固定 2× 误认成 Auto，随后动态倍率又把用户选择改回去。
            if (Math.Abs(value - 1.5f) < 0.001f)
            {
                return Scale15Tag;
            }

            if (Math.Abs(value - 2f) < 0.001f)
            {
                return Scale2Tag;
            }

            return value.ToString("0.0", CultureInfo.InvariantCulture);
        }

        return ScaleAutoTag;
    }

    public static VideoSuperResolutionScale FindScale(string? tag)
    {
        string normalized = NormalizeScale(tag);
        foreach (VideoSuperResolutionScale scale in ScaleChoices)
        {
            if (string.Equals(scale.Tag, normalized, StringComparison.Ordinal))
            {
                return scale;
            }
        }

        // 旧滑块留下的 1.6/1.7/1.8/1.9 不在下拉选项里，按最近的固定档展示；
        // 倍率本身仍按原数值生效，不能被误当成 Auto。
        if (normalized != ScaleAutoTag)
        {
            float value = ResolveScale(normalized);
            return value < 1.75f ? ScaleChoices[1] : ScaleChoices[2];
        }

        return ScaleChoices[0];
    }

    public static bool IsAutoScale(string? tag) => NormalizeScale(tag) == ScaleAutoTag;

    public static float ResolveScale(string? tag)
    {
        string normalized = NormalizeScale(tag);
        if (normalized == ScaleAutoTag)
        {
            return 2f;
        }

        return float.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
            ? Math.Clamp(value, 1.5f, 2f)
            : 2f;
    }

    private static bool HasAdapter(Func<string, bool> match)
    {
#if HAS_UNO
        _ = match;
        return false;
#else
        try
        {
            using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; ; i++)
            {
                if (factory.EnumAdapters1(i, out IDXGIAdapter1? adapter).Failure || adapter is null)
                {
                    break;
                }

                using (adapter)
                {
                    if (match(adapter.Description1.Description ?? string.Empty))
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
            // 探测失败按不支持处理，播放本身不受影响。
        }

        return false;
#endif
    }

    private static string DetectGpuName()
    {
#if HAS_UNO
        return string.Empty;
#else
        try
        {
            using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            string firstName = string.Empty;
            for (uint i = 0; ; i++)
            {
                if (factory.EnumAdapters1(i, out IDXGIAdapter1? adapter).Failure || adapter is null)
                {
                    break;
                }

                using (adapter)
                {
                    string name = adapter.Description1.Description ?? string.Empty;
                    if (firstName.Length == 0)
                    {
                        firstName = name;
                    }

                    if (IsNvidiaRtx(name) || IsIntelVsr(name))
                    {
                        return name;
                    }
                }
            }

            return firstName;
        }
        catch
        {
            return string.Empty;
        }
#endif
    }

    private static bool IsNvidiaRtx(string name) =>
        name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
        && name.Contains("RTX", StringComparison.OrdinalIgnoreCase);

    private static bool IsIntelVsr(string name) =>
        name.Contains("Intel", StringComparison.OrdinalIgnoreCase)
        && (name.Contains("Arc", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Core Ultra", StringComparison.OrdinalIgnoreCase));
}
