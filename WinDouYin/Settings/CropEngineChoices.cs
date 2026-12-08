using System;
using System.Collections.Generic;

namespace WinDouYin;

/// <summary>黑边裁剪方案的一项；Tag 落进 settings.json。</summary>
public sealed record CropEngineChoice(string Tag, string TitleKey)
{
    public string DisplayName => Strings.Get(TitleKey);
}

/// <summary>
/// 黑边裁剪方案：D3D11 max（跨厂商）或 NVDEC B2（NVIDIA）。只决定分析
/// worker，不改变主播放解码/渲染；GPU 选择只对 D3D11 方案生效。
/// </summary>
public static class CropEngineChoices
{
    public const string D3d11Tag = "d3d11";
    public const string NvdecTag = "nvdec";
    public const string DefaultTag = D3d11Tag;

    public static readonly IReadOnlyList<CropEngineChoice> Choices =
    [
        new(D3d11Tag, "Settings_CropEngineD3d11/Text"),
        new(NvdecTag, "Settings_CropEngineNvdec/Text"),
    ];

    private static string _currentTag = DefaultTag;

    /// <summary>设置值；由 AppSettingsViewModel 装载/改动时同步。</summary>
    public static string CurrentTag
    {
        get => _currentTag;
        set => _currentTag = Normalize(value);
    }

    /// <summary>实际运行值：环境变量 WDY_CROP_ENGINE 仍可覆盖设置，供探针/调试。</summary>
    public static string RuntimeTag
    {
        get
        {
            string env = (Environment.GetEnvironmentVariable("WDY_CROP_ENGINE") ?? string.Empty).Trim();
            return Normalize(env.Length == 0 ? _currentTag : env);
        }
    }

    public static CropEngineChoice Find(string? tag)
    {
        string normalized = Normalize(tag);
        foreach (CropEngineChoice choice in Choices)
        {
            if (string.Equals(choice.Tag, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return choice;
            }
        }
        return Choices[0];
    }

    public static string Normalize(string? tag)
    {
        string want = (tag ?? string.Empty).Trim().ToLowerInvariant();
        return want switch
        {
            NvdecTag => NvdecTag,
            "off" => "off",
            _ => D3d11Tag,
        };
    }

    public static bool IsD3d11(string? tag) => Normalize(tag) == D3d11Tag;

    public static bool IsNvdec(string? tag) => Normalize(tag) == NvdecTag;

    public static bool IsOff(string? tag) => Normalize(tag) == "off";
}