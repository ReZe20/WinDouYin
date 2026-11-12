using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinDouYin.Contracts;

namespace WinDouYin.Controls;

/// <summary>
/// 「整幅显示 + 模糊铺底」的图片格：底层铺同一张封面的糊图（<see cref="BlurCover"/>，
/// 128 宽三趟盒式模糊 + 全应用共用一份 LRU），上层用 <see cref="Stretch.Uniform"/> 把原图
/// 整幅等比居中——Image 的留白是透明的，正好把底下那层糊图透出来，不再像
/// <see cref="Stretch.UniformToFill"/> 那样把画面裁成封面格的比例。
/// <para>
/// 收藏 → 收藏夹的三处封面共用这一枚（卡片静态卡面 / 展卡第一帧那张静态封面 /
/// FlipView 翻出来的每一页），所以展卡第一帧仍与卡面逐像素重合，FlipView 淡上来那一拍
/// 也不会从「裁切填满」跳成「整幅 + 糊底」。
/// </para>
/// <para>
/// 两枚属性分开给是有原因的：<see cref="Source"/> 是已经解码好的 BitmapImage
/// （<c>ImageDiskCache.Resolve</c> 出来的本地缓存 URI），而糊图要的是原始网络地址——
/// BlurCover 走 HttpClient 拉图解码，喂本地文件路径是取不到的。
/// </para>
/// 标准 XAML UserControl（与项目里其余 21 枚同一形态）。**别退回纯代码构造 Content**：
/// WinUI 3 的托管 UserControl 子类缺了 <c>Application.LoadComponent</c> 那一步内部初始化，
/// 首次进可视化树会 QI 失败裸抛「不支持此接口」（0x80004001 / 0x80004002，
/// 与 ChatInputBox.cs 记的 TitleBar / RichEditBox / Layout 同一家族）。
/// 症状就是进用户页「收藏」页签（这枚控件第一次被 ItemsRepeater 实例化）时调试器断在 COM 异常上。
/// WinUI 3 / Uno(Skia) 两档都由共享 glob 吃到这份 xaml，各自生成 InitializeComponent。
/// </summary>
public sealed partial class BlurFillImage : UserControl
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source),
        typeof(ImageSource),
        typeof(BlurFillImage),
        new PropertyMetadata(null, OnSourceChanged));

    public static readonly DependencyProperty BlurUrlProperty = DependencyProperty.Register(
        nameof(BlurUrl),
        typeof(string),
        typeof(BlurFillImage),
        new PropertyMetadata(string.Empty, OnBlurUrlChanged));

    /// <summary>ItemsRepeater / FlipViewItem 会回收复用模板元素，换 DataContext 时旧那一发糊图可能后到。</summary>
    private int _version;

    public BlurFillImage()
    {
        InitializeComponent();
    }

    /// <summary>整幅显示的清晰封面。给 null 就只剩底层（外部通常还垫着一枚文件夹占位字形）。</summary>
    public ImageSource? Source
    {
        get => (ImageSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>模糊铺底用的原始封面地址；空串即收掉铺底。与 <see cref="Source"/> 是同一张图的两条取法。</summary>
    public string BlurUrl
    {
        get => (string)GetValue(BlurUrlProperty);
        set => SetValue(BlurUrlProperty, value);
    }

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((BlurFillImage)d).FrontImage.Source = e.NewValue as ImageSource;

    private static void OnBlurUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((BlurFillImage)d).LoadBackdrop((string)e.NewValue ?? string.Empty);

    /// <summary>
    /// 铺底装载：命中 BlurCover 的 LRU 时几乎同步回来（同一张封面在卡面/展卡/FlipView 首页
    /// 会被问三次，实际只解一次）。拿不到就保持收起，让外层的底色与占位字形顶着，不影响清晰图。
    /// </summary>
    private async void LoadBackdrop(string url)
    {
        int version = ++_version;
        Backdrop.Visibility = Visibility.Collapsed;

        if (url.Length == 0)
        {
            Backdrop.Source = null;
            return;
        }

        ImageSource? image = null;
        try
        {
            image = await BlurCover.LoadAsync(url);
        }
        catch (Exception ex)
        {
            // 与 FeaturedPreviewControl 同一口径：糊图拿不到不影响正片（Uno 档那条路可能抛 URL 非法）
            MfLog.Write("app: 收藏夹铺底失败 " + ex.GetType().Name
                + " · 0x" + ex.HResult.ToString("X8") + " · " + ex.Message);
        }

        if (version != _version)
        {
            return;
        }

        try
        {
            Backdrop.Source = image;
            Backdrop.Visibility = image is not null ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            // 挂不上不能把整张卡带崩：收起铺底，退回外层底色 + 占位字形，并留一条带 HResult 的线索
            Backdrop.Visibility = Visibility.Collapsed;
            MfLog.Write("app: 收藏夹铺底挂载失败 " + ex.GetType().Name
                + " · 0x" + ex.HResult.ToString("X8") + " · " + ex.Message);
        }
    }
}
