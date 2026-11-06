namespace WinDouYin;

/// <summary>
/// 「播放页背景板」里的一个选项。<c>Tag</c> 落进 settings.json、也是 <see cref="Controls.StageBackdropLayer"/>
/// 认层用的键；<c>TitleKey</c> 指 resw。三条信息（标签 / 文案 / 画哪支画刷）里前两条在这张表，
/// 第三条在控件 XAML 的那支 Border 上——两处靠 <c>Tag</c> 对齐，加档要同时改两边（离屏探针会核对）。
/// </summary>
public sealed record StageBackdrop(string Tag, string TitleKey)
{
    /// <summary>界面显示名：每次取值都按当前显示语言从 resw 解析，与 <see cref="AppTheme.DisplayName"/> 同一口径。</summary>
    public string DisplayName => Strings.Get(TitleKey);
}

/// <summary>
/// 「图片」那一档的填充方式。<c>Tag</c> 落进 settings.json，<c>TitleKey</c> 指 resw，
/// 与 <see cref="StageBackdrop"/> 同一套写法。前三种对应 <c>ImageBrush.Stretch</c>，
/// <c>Tile</c> 是"复制"——按可用宽度的 1/4 当瓦片边长摆一片重复（不是原图像素尺寸平铺，
/// 见 <c>StageBackdropLayer.RebuildTiles</c>）。
/// </summary>
public sealed record BackdropImageFill(string Tag, string TitleKey)
{
    /// <summary>界面显示名：按当前显示语言从 resw 解析。</summary>
    public string DisplayName => Strings.Get(TitleKey);
}

/// <summary>
/// 「播放页背景板」的全部档位，取值就是 WinUI 自带的那批 background 画刷
/// （generic.xaml 2.3.9 里 <c>CardBackgroundFillColor*</c> / <c>SmokeFillColorDefault</c> /
/// <c>LayerFillColor*</c> / <c>SolidBackgroundFillColor*</c> / <c>AcrylicBackgroundFillColor*</c> 那几族，
/// WinUI Gallery 的 Color → Background 页列的就是它们），外加「跟随窗口」「纯色」（可调色）与「图片」（可上传、可选填充方式）三档自定的底。
///
/// <b>为什么只有画刷这一族、没有 Mica / 桌面亚克力：</b>那两样是 <c>Window.SystemBackdrop</c> 的专属物，
/// 2.3.9 元数据里 <c>FrameworkElement</c> 上没有 <c>SystemBackdrop</c> 这一枚，挂不到页面里的某块区域；
/// 换它们等于换整窗材质（标题栏、导航栏一起变），不属于「播放页背景板」。所以这里的每一档
/// 都是能铺在 <c>Border.Background</c> 上的画刷。
///
/// 顺序即展开区里的顺序（控件那一侧也按这个顺序摆，读起来对得上）。
/// </summary>
public static class StageBackdrops
{
    /// <summary>默认档：什么都不铺，就是加这枚设置之前的样子（透出主窗那层桌面亚克力）。</summary>
    public const string DefaultTag = "Window";

    /// <summary>纯色档的 Tag：颜色不在这张表里，它单独存一枚 <c>AppSettings.StageBackdropColor</c>。</summary>
    public const string CustomTag = "Custom";

    /// <summary>图片档的 Tag：图片与填充方式各存一枚（<c>AppSettings.StageBackdropImage/…ImageMode</c>）。</summary>
    public const string ImageTag = "Image";

    // 顺序即展开区里的顺序
    public static readonly IReadOnlyList<StageBackdrop> Choices =
    [
        // ── 两档自定的底：跟随窗口 / 纯色（颜色由 AppSettings.StageBackdropColor 带着，默认黑） ──
        new(DefaultTag, "Settings_StageBackdropWindow/Text"),
        new(CustomTag, "Settings_StageBackdropCustom/Text"),

        // ── 半透明的浮层底：卡片 / 烟幕 / 图层（深浅都只有一层薄纱，最接近"什么都不铺"） ──
        new("CardDefault", "Settings_StageBackdropCardDefault/Text"),
        new("CardSecondary", "Settings_StageBackdropCardSecondary/Text"),
        new("CardTertiary", "Settings_StageBackdropCardTertiary/Text"),
        new("Smoke", "Settings_StageBackdropSmoke/Text"),
        new("LayerDefault", "Settings_StageBackdropLayerDefault/Text"),
        new("LayerAlt", "Settings_StageBackdropLayerAlt/Text"),

        // ── 不透明实底：深色下 #1C1C1C ~ #2C2C2C 四档，浅色下是 #EEEEEE ~ #FFFFFF ──
        new("SolidBase", "Settings_StageBackdropSolidBase/Text"),
        new("SolidSecondary", "Settings_StageBackdropSolidSecondary/Text"),
        new("SolidTertiary", "Settings_StageBackdropSolidTertiary/Text"),
        new("SolidQuarternary", "Settings_StageBackdropSolidQuarternary/Text"),

        // ── 亚克力：薄（浮层那一档）/ 浓（基底那一档）/ 主题色 ──
        new("Acrylic", "Settings_StageBackdropAcrylic/Text"),
        new("AcrylicBase", "Settings_StageBackdropAcrylicBase/Text"),
        new("Accent", "Settings_StageBackdropAccent/Text"),

        // ── 用户自己的图片：路径与填充方式另存两枚，见 AppSettings ──
        new(ImageTag, "Settings_StageBackdropImage/Text"),
    ];

    /// <summary>
    /// 老 Tag 的落脚点：<c>Black</c> 是"纯黑"那一档的旧名，现在并进可调色的"纯色"，
    /// 盘上留着的旧值仍认（不然升级后用户的纯黑会突然变回"跟随窗口"）。
    /// </summary>
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["Black"] = CustomTag,
    };

    /// <summary>图片那一档的填充方式，顺序即下拉里的顺序。</summary>
    public static readonly IReadOnlyList<BackdropImageFill> ImageFills =
    [
        new("Uniform", "Settings_StageBackdropFillUniform/Text"),
        new("UniformToFill", "Settings_StageBackdropFillUniformToFill/Text"),
        new("Fill", "Settings_StageBackdropFillFill/Text"),
        new("Tile", "Settings_StageBackdropFillTile/Text"),
    ];

    /// <summary>认不出来的填充方式一律回"等比适应"：整张图都在，不会莫名其妙裁掉一半。</summary>
    public static BackdropImageFill FindFill(string? tag) =>
        ImageFills.FirstOrDefault(f => f.Tag == tag) ?? ImageFills[0];

    /// <summary>认不出来的值（旧档、手改的 json、以后删掉的档）一律回默认档——宁可透出窗口，也别突然给一块黑。</summary>
    public static StageBackdrop Find(string? tag)
    {
        if (tag is not null && Aliases.TryGetValue(tag, out string? mapped))
        {
            tag = mapped;
        }

        return Choices.FirstOrDefault(b => b.Tag == tag) ?? Choices[0];
    }
}
