
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace WinDouYin.Controls;

/// <summary>
/// 播放页的背景板：铺在整页最底下的一层材质，管的是视频黑边那圈。
///
/// 用法：<c>&lt;controls:StageBackdropLayer Backdrop="{x:Bind Settings.AppSettingsVM.StageBackdrop, Mode=OneWay}" /&gt;</c>
/// 摆在宿主 Grid 的**第一枚**子元素（推荐 / 关注 / 朋友 / 分享四个页面各一份），两个视频页与右缘刻度条都在它上面滑。
/// 摆在这里而不是塞进 <see cref="MfStageControl"/>：换台是两页对滑，板子钉在页面上才不跟着走，
/// 两张卡之间那 12 的一线缝也才是同一块底（与播放列表刻度条同一条理由）。
///
/// 这一层不吃指针（XAML 根上 IsHitTestVisible=False）：宿主的滚轮换台、按住拖拽都靠
/// 那层 Transparent 的 Grid 命中，板子一吃命中，滚轮就断在视频黑边上。
///
/// 档位与画刷的对应在 XAML：每支 Border 挂一个 <c>Tag</c>，与 <see cref="StageBackdrops.Choices"/> 一一对齐。
/// 这里只按 Tag 切可见性——加档 = 表里加一行 + XAML 里加一支 Border，不用改这段代码。
/// </summary>
public sealed partial class StageBackdropLayer : UserControl
{
    /// <summary>当前选中的档（取值见 <see cref="StageBackdrops.Choices"/> 的 Tag）。</summary>
    public static readonly DependencyProperty BackdropProperty =
        DependencyProperty.Register(
            nameof(Backdrop),
            typeof(string),
            typeof(StageBackdropLayer),
            new PropertyMetadata(StageBackdrops.DefaultTag, OnBackdropChanged));

    /// <summary>「纯色」那一档的颜色（默认黑）。别的档用不上它，改了也只影响那一支 Border。</summary>
    public static readonly DependencyProperty BackdropColorProperty =
        DependencyProperty.Register(
            nameof(BackdropColor),
            typeof(Color),
            typeof(StageBackdropLayer),
            new PropertyMetadata(Colors.Black, OnBackdropColorChanged));

    /// <summary>「图片」那一档用哪张图；没选过就是 null，那一层透明。</summary>
    public static readonly DependencyProperty BackdropImageProperty =
        DependencyProperty.Register(
            nameof(BackdropImage),
            typeof(ImageSource),
            typeof(StageBackdropLayer),
            new PropertyMetadata(null, OnBackdropImageChanged));

    /// <summary>「图片」那一档的填充方式，取值见 <see cref="StageBackdrops.ImageFills"/>。</summary>
    public static readonly DependencyProperty BackdropImageModeProperty =
        DependencyProperty.Register(
            nameof(BackdropImageMode),
            typeof(string),
            typeof(StageBackdropLayer),
            new PropertyMetadata("Uniform", OnBackdropImageChanged));

    /// <summary>
    /// 一支复用的画刷：调色板拖起来是连续改色的，每帧 new 一支会一路把合成线程刷爆。
    /// </summary>
    private readonly SolidColorBrush _customBrush;

    /// <summary>图片那一层用的画刷：Stretch 随填充方式改，画刷本身只建一次（平铺时多支瓦片共用它）。</summary>
    private readonly ImageBrush _imageBrush = new();

    public StageBackdropLayer()
    {
        InitializeComponent();

        _customBrush = new SolidColorBrush(BackdropColor);
        CustomSheet.Background = _customBrush;

        ImageSheet.Background = _imageBrush;
        ApplyBackdropImage();

        // 平铺那一档的瓦片是按可用尺寸算的，尺寸一变就得重摆（窗口缩放、缩略图/全屏两种用法都会碰到）
        ImageTileSheet.SizeChanged += (_, _) => RebuildTiles();

        // 构造时按默认档摆一次：x:Bind 的初值会走一遍 setter，但设计器/手工放这一层时也得是对的样子
        Apply(Backdrop);

        // 铺满整页时圆角是 0（默认），可一旦当作缩略图预览放进圆角外框里，四角就会顶出直角——
        // Border 只把 Background / BorderBrush 画成圆角，**不裁子元素**，那 14 支材质 Border 是方的。
        // 转发 Control 自带的 CornerRadius（这一层自己没有背景，不会重复画角），
        // 让材质块跟着外框一起圆。Uno 替身没有材质，不用接这一手。
        RegisterPropertyChangedCallback(CornerRadiusProperty, (_, _) => ApplyCornerRadius(CornerRadius));
        ApplyCornerRadius(CornerRadius);
    }

    /// <summary>用哪一档材质；认不出来的值回默认档（见 <see cref="StageBackdrops.Find"/>）。</summary>
    public string Backdrop
    {
        get => (string)GetValue(BackdropProperty);
        set => SetValue(BackdropProperty, value);
    }

    /// <summary>「纯色」那一档用哪种颜色；只灌给 <c>CustomSheet</c>，别的档不看它。</summary>
    public Color BackdropColor
    {
        get => (Color)GetValue(BackdropColorProperty);
        set => SetValue(BackdropColorProperty, value);
    }

    private static void OnBackdropChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StageBackdropLayer)d).Apply(e.NewValue as string);

    private static void OnBackdropColorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StageBackdropLayer)d).ApplyBackdropColor((Color)e.NewValue);

    /// <summary>「图片」那一档用哪张图（null＝没选过，这一层透明）。</summary>
    public ImageSource? BackdropImage
    {
        get => (ImageSource?)GetValue(BackdropImageProperty);
        set => SetValue(BackdropImageProperty, value);
    }

    /// <summary>「图片」那一档怎么铺：等比适应 / 等比填充 / 拉伸 / 平铺复制。</summary>
    public string BackdropImageMode
    {
        get => (string)GetValue(BackdropImageModeProperty);
        set => SetValue(BackdropImageModeProperty, value);
    }

    private static void OnBackdropImageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((StageBackdropLayer)d).ApplyBackdropImage();

    /// <summary>只改那一支画刷的颜色：复用同一支，不重建，拖调色板才不闪。</summary>
    private void ApplyBackdropColor(Color color) => _customBrush.Color = color;

    /// <summary>
    /// 图片层：源与铺法一次摆好。等比适应 / 等比填充 / 拉伸落到 <see cref="ImageBrush.Stretch"/>；
    /// "平铺复制"另走一块 Canvas（见 <see cref="RebuildTiles"/>），所以那一档把 Border 的背景摘掉。
    /// </summary>
    private void ApplyBackdropImage()
    {
        bool tile = string.Equals(BackdropImageMode, "Tile", StringComparison.Ordinal);

        _imageBrush.ImageSource = BackdropImage;
        _imageBrush.Stretch = BackdropImageMode switch
        {
            "UniformToFill" => Stretch.UniformToFill,
            "Fill" => Stretch.Fill,
            "Tile" => Stretch.UniformToFill,   // 平铺时每片瓦片都要填满，别留白边
            _ => Stretch.Uniform,
        };

        ImageSheet.Background = tile ? null : _imageBrush;

        Apply(Backdrop);
    }

    /// <summary>
    /// 平铺：按可用宽度的 1/4 当瓦片边长（最小 40），铺满整块 Canvas。
    /// 不取原图的像素尺寸——那要等 <c>BitmapImage</c> 解码完才有，还得处理"图比区域大"的一堆边界。
    ///
    /// 圆角不用 Clip：WinUI 3 的 <c>UIElement.Clip</c> 只认 <c>RectangleGeometry</c>（直角），
    /// <c>PathGeometry</c> 赋不进去（CS0266）。改成"每片瓦片 = 一支 Border，Background 就是那支
    /// ImageBrush"——Border 的 Background 本来就会按自己的 CornerRadius 裁，于是只给四角那四片
    /// 各自圆一个角，整块的外轮廓就是圆的，跟其它 14 档材质的做法完全一致。
    /// </summary>
    private void RebuildTiles()
    {
        ImageTileCanvas.Children.Clear();

        double width = ImageTileCanvas.ActualWidth;
        double height = ImageTileCanvas.ActualHeight;
        if (BackdropImage is null || width <= 0 || height <= 0)
        {
            return;
        }

        double tile = Math.Max(40, width / 4);
        int columns = (int)Math.Ceiling(width / tile);
        int rows = (int)Math.Ceiling(height / tile);
        if ((long)columns * rows > 240)
        {
            // 窗口特别大时别把子元素堆到几千个；这一档本来就是给缩略图/常规窗口看的
            return;
        }

        double r = CornerRadius.TopLeft;
        for (int row = 0; row < rows; row++)
        {
            for (int column = 0; column < columns; column++)
            {
                double topLeft = row == 0 && column == 0 ? r : 0;
                double topRight = row == 0 && column == columns - 1 ? r : 0;
                double bottomLeft = row == rows - 1 && column == 0 ? r : 0;
                double bottomRight = row == rows - 1 && column == columns - 1 ? r : 0;

                var cell = new Border
                {
                    Background = _imageBrush,
                    Width = tile,
                    Height = tile,
                    CornerRadius = new CornerRadius(topLeft, topRight, bottomRight, bottomLeft),
                };

                Canvas.SetLeft(cell, column * tile);
                Canvas.SetTop(cell, row * tile);
                ImageTileCanvas.Children.Add(cell);
            }
        }
    }

    /// <summary>
    /// 按档切层：Tag 对上的那一支可见，其余 Collapsed。"跟随窗口"没有对应的 Border，
    /// 于是全收——底下主窗那层桌面亚克力自己会透上来。
    /// </summary>
    private void Apply(string? tag)
    {
        string resolved = StageBackdrops.Find(tag).Tag;

        // 图片那两层的 Tag 都是 Image，靠填充方式决定显示哪一层：平铺走 Canvas，其余走 ImageBrush
        bool tile = string.Equals(resolved, StageBackdrops.ImageTag, StringComparison.Ordinal)
            && string.Equals(BackdropImageMode, "Tile", StringComparison.Ordinal);

        foreach (UIElement child in Sheets.Children)
        {
            if (child is not Border sheet)
            {
                continue;
            }

            bool match = string.Equals(sheet.Tag as string, resolved, StringComparison.Ordinal);
            if (sheet == ImageSheet)
            {
                match &= !tile;
            }
            else if (sheet == ImageTileSheet)
            {
                match &= tile;
            }

            sheet.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
        }

        if (tile)
        {
            RebuildTiles();
        }
    }

    /// <summary>
    /// 把 <see cref="Control.CornerRadius"/> 抄给每一支材质 Border。加档时不用管这里——
    /// 遍历的是 <c>Sheets</c> 的子元素，XAML 里新加一支就自动跟上。
    /// </summary>
    private void ApplyCornerRadius(CornerRadius radius)
    {
        foreach (UIElement child in Sheets.Children)
        {
            if (child is Border sheet)
            {
                sheet.CornerRadius = radius;
            }
        }

        RebuildTiles();
    }
}
