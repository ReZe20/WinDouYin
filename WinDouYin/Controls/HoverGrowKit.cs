using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace WinDouYin.Controls;

/// <summary>
/// 悬停浮卡共用的那把尺：曲线、时长、延迟、布局属性补间、按名字找模板件、缩放原点偏移。
/// 精选页与 AI 抖音页各摆各的浮卡（两页的卡面内容不一样），但"怎么动"必须是一条口径——
/// 所以这两页共用这一份，别把它抄成第二本账（两处曲线一旦分叉，观感差异是查不出来的那种）。
/// </summary>
internal static class HoverGrowKit
{
    /// <summary>展开到位的缩放。起点 1.0 就是卡面本身的大小：第一帧必须与固态卡逐像素重合。</summary>
    public const double CardScale = 1.16;
    public const double CardRestScale = 1.0;

    /// <summary>悬停满这一秒才浮详情卡（扫过去的一排不该每张都弹一张）。</summary>
    public const int HoverDelayMilliseconds = 1000;

    /// <summary>已经浮着一张时滑到邻卡：再等这 0.3 秒就换新的那张。要调"连滑换卡"的手感就改这个数。</summary>
    public const int HoverSwitchDelayMilliseconds = 300;

    /// <summary>展开与收起各自一拍。</summary>
    public const int GrowMilliseconds = 1000;
    public const int CollapseMilliseconds = 1000;

    /// <summary>"多出来那几截"把盒子撑开的时长（收缩时同档落回去）。撑开过程中里面的字被面板包着，涨出来一行露出一行。</summary>
    public const int ExtraOpenMilliseconds = 420;

    /// <summary>封面上角标淡出/淡回的时长：与撑开同一拍。</summary>
    public const int BadgeFadeMilliseconds = 420;

    /// <summary>标准鼠标滚轮一格 = delta 120（与舞台页换台用的同一口径）。</summary>
    public const int WheelNotch = 120;

    /// <summary>在浮层上滚一格推多少像素。这一发没法照抄列表自己的手感（ScrollViewer 那套按系统行高算，不对外给），
    /// 先按一格 120px 落；手感要调就改这个数。</summary>
    public const double WheelPixelsPerNotch = 120;

    /// <summary>浮层/替身模板里那两层底的名字：常态层与悬停高亮层。收缩时按这两个名字找过去接透明度。</summary>
    public static readonly string[] FillNames = { "GrowRestFill", "GrowHighlight" };

    /// <summary>
    /// Fluent motion 规范那两条三次贝塞尔，用 <see cref="SplineDoubleKeyFrame.KeySpline"/> 落进 Storyboard：
    /// 展开 = "现有元素点到点" cubic-bezier(0.55,0.55,0,1)，收起 = "直接退出" cubic-bezier(0,0,0,1)。
    /// <see cref="DoubleAnimation"/> 的 EasingFunction 家族里没有这两条，只有样条关键帧吃得下。
    /// 每条动画各造一份，关键帧对象不共享。
    /// </summary>
    public static Timeline Timeline(double from, double to, int milliseconds, int delayMilliseconds, bool entering)
    {
        var board = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(milliseconds),
            BeginTime = TimeSpan.FromMilliseconds(delayMilliseconds),
        };

        board.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
            Value = from,
        });
        board.KeyFrames.Add(new SplineDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(milliseconds)),
            Value = to,
            KeySpline = entering
                ? new KeySpline { ControlPoint1 = new Point(0.55, 0.55), ControlPoint2 = new Point(0, 1) }
                : new KeySpline { ControlPoint1 = new Point(0, 0), ControlPoint2 = new Point(0, 1) },
        });

        return board;
    }

    /// <summary>
    /// 布局属性（Height 这一类）用的补间：必须开 <see cref="DoubleAnimation.EnableDependentAnimation"/>，
    /// 否则这一发根本不动。样条关键帧吃不下布局属性，曲线只能在 <see cref="EasingFunction"/> 家族里挑，
    /// 取 CubicEase 的 EaseOut 近似规范那条"点到点"（起点近线性、结尾强减速）。
    /// </summary>
    public static Timeline Dependent(double from, double to, int milliseconds, int delayMilliseconds)
        => new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(milliseconds),
            BeginTime = TimeSpan.FromMilliseconds(delayMilliseconds),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

    /// <summary>按 x:Name 在子树里找一件（浮卡那几截、两层底、视频占位都靠名字拿）。
    /// 浮层与替身共用同一张模板，所以每次都得从各自那棵子树里现找，不能记账。</summary>
    public static FrameworkElement? FindByName(DependencyObject root, string name)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element && element.Name == name)
            {
                return element;
            }

            if (FindByName(child, name) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    /// <summary>
    /// 把缩放原点按"这一页塞不塞得下"偏一偏：多出来那一圈往有空间的那侧长，位置一动不动
    /// （第一帧永远钉在被悬停那枚卡的格子上；整块挪位就是"第一行那几张被推下去"的老毛病）。
    /// 区间容得下理想值就一点都不偏；两头都不够时保持理想值——宁可被窗口切掉一点，也不动第一帧。
    /// </summary>
    public static Point BiasOrigin(Point ideal, Rect slot, double width, double height, Rect page, double scale)
    {
        double slackX = width * (scale - 1);
        double slackY = height * (scale - 1);

        return new Point(
            BiasAxis(ideal.X, slot.X, slot.X + width, page.X, page.X + page.Width, slackX),
            BiasAxis(ideal.Y, slot.Y, slot.Y + height, page.Y, page.Y + page.Height, slackY));
    }

    /// <summary>
    /// 展开到位后浮层要挪多少才整张进 <paramref name="page"/>：X 正数往右（左边被切）、负数往左；
    /// Y 正数往下（顶部被切）、负数往上（底部被切）。缩放原点偏置只能让它"少长一点"，
    /// 挪不动已经露在页外的那一截 —— 那种情况只能平移（卡片被列表顶/底/左/右切掉时就是这一档）。
    /// 两头都塞不下（浮层比页还大）时保左上：标题与作者在上半、首列贴左，切右下损失最小。
    /// <paramref name="inset"/> 是离页边留的像素，取 0 就是"只在真被切时才动"。
    /// </summary>
    public static Point SlideShift(
        Rect slot, double width, double height, Point origin, Rect page, double scale, double inset)
    {
        if (page.Width <= 0 || page.Height <= 0 || width <= 0 || height <= 0)
        {
            return default;
        }

        double visualLeft = slot.X - origin.X * width * (scale - 1);
        double visualTop = slot.Y - origin.Y * height * (scale - 1);
        double visualRight = visualLeft + width * scale;
        double visualBottom = visualTop + height * scale;

        double needRight = page.Left + inset - visualLeft;
        double needLeft = visualRight - (page.Right - inset);
        double needDown = page.Top + inset - visualTop;
        double needUp = visualBottom - (page.Bottom - inset);

        double dx = needRight > 0 ? needRight : (needLeft > 0 ? -needLeft : 0);
        double dy = needDown > 0 ? needDown : (needUp > 0 ? -needUp : 0);
        return new Point(dx, dy);
    }

    /// <summary>浮层/替身那枚缩放：模板根上是一个 TransformGroup（先缩放、再平移），这里取缩放那一段。
    /// 老模板只挂了一枚裸 ScaleTransform 时照样取得回来（取不到平移就只缩放，不会崩）。</summary>
    public static ScaleTransform? ScaleOf(FrameworkElement presenter) =>
        presenter.RenderTransform is TransformGroup group
            ? group.Children.OfType<ScaleTransform>().FirstOrDefault()
            : presenter.RenderTransform as ScaleTransform;

    /// <summary>浮层/替身那枚平移：卡片被列表某条边切掉时用它把整张浮层挪进窗口，平时是 0。</summary>
    public static TranslateTransform? ShiftOf(FrameworkElement presenter) =>
        presenter.RenderTransform is TransformGroup group
            ? group.Children.OfType<TranslateTransform>().FirstOrDefault()
            : null;

    /// <summary>单轴的原点区间：往负方向最多吃掉"这一侧还剩多少页"，往正方向同理（都是按放大多出来那圈分的账）。</summary>
    public static double BiasAxis(double ideal, double from, double to, double pageFrom, double pageTo, double extra)
    {
        if (extra <= 0)
        {
            return ideal;
        }

        double max = Math.Clamp((from - pageFrom) / extra, 0, 1);
        double min = Math.Clamp(1 - (pageTo - to) / extra, 0, 1);
        if (min > max)
        {
            return ideal;
        }

        return Math.Clamp(ideal, min, max);
    }

    /// <summary>缩放原点 = 封面那一格的中心（横向居中、纵向取封面中心）。这样展开时封面钉在原地，
    /// 只有下面与两侧长出去；拿不到封面（模板没实例化）就退回整张的中心。</summary>
    public static Point CoverCenterOrigin(FrameworkElement? host, FrameworkElement? cover, double floatHeight)
    {
        if (host is null || cover is null || floatHeight <= 0 || cover.ActualHeight <= 0)
        {
            return new Point(0.5, 0.5);
        }

        Rect box = cover.TransformToVisual(host)
            .TransformBounds(new Rect(0, 0, cover.ActualWidth, cover.ActualHeight));
        return new Point(0.5, Math.Clamp((box.Y + box.Height / 2) / floatHeight, 0, 1));
    }

    /// <summary>
    /// 浮层"该被裁成哪一格" = 锚卡上层所有滚动器可见框的交集（换算到 <paramref name="host"/> 坐标）。
    /// 口径照模板量：ScrollViewer 的 Padding 是落成 ScrollContentPresenter 的 <c>Margin</c> 的（在主题字典里可查），
    /// 真把卡片切掉的是内缩 Padding 之后那一格，不是 ScrollViewer 的整框 —— 差这一圈，浮层末尾那一裁就压不在卡的切口上。
    /// 横滚带也算进来：AI 那一排视频卡的左右切来自它自己那条横向 ScrollViewer，纵向切来自对话视口，两头的账不在同一枚上。
    /// 找不到任何滚动器就退回 <paramref name="host"/> 整框（等于不裁）。
    /// </summary>
    public static Rect ListViewport(FrameworkElement? card, FrameworkElement host)
    {
        Rect all = new(0, 0, host.ActualWidth, host.ActualHeight);
        Rect box = all;
        bool any = false;

        for (DependencyObject? node = card is null ? null : VisualTreeHelper.GetParent(card);
             node is not null && !ReferenceEquals(node, host);
             node = VisualTreeHelper.GetParent(node))
        {
            if (node is not ScrollViewer scroll || scroll.ActualWidth <= 0 || scroll.ActualHeight <= 0)
            {
                continue;
            }

            Thickness pad = scroll.Padding;
            double w = Math.Max(0, scroll.ActualWidth - pad.Left - pad.Right);
            double h = Math.Max(0, scroll.ActualHeight - pad.Top - pad.Bottom);
            if (w <= 0 || h <= 0)
            {
                continue;
            }

            box = Intersect(box, scroll.TransformToVisual(host)
                .TransformBounds(new Rect(pad.Left, pad.Top, w, h)));
            any = true;
        }

        return any ? box : all;
    }

    /// <summary>
    /// 给收回那一路装一枚"渐裁"矩形（挂在浮层自己身上，坐标是浮层的<b>本地</b>坐标）。
    /// 起点 = 整枚罩住浮层当下那一格（一点不裁：展开那一秒浮层照样能盖到列表之外，这是平移换来的能力）；
    /// 终点 = 列表可见框切到卡面的那一块，与底下那张固态卡的可见区逐像素重合 —— 撤层那一帧不再"少一块"，
    /// 反向的展开第一帧也不再"多一块"（展开时 Clip 是摘掉的，起点这枚矩形本身就覆盖整张）。
    /// 矩形只能整体平移（一枚 <see cref="TranslateTransform"/>），所以每根轴只治一条边；
    /// 同一根轴两头都被切（视口比浮层还小）就退回不裁，宁留那一帧跳也不演一半。
    /// 返回值是要演回 0 的那枚平移；不需要裁时返回 null，同时把上一发残留的 Clip 摘掉。
    /// </summary>
    public static TranslateTransform? RetractClip(
        FrameworkElement presenter, Rect slot, Rect viewport, double width, double height)
    {
        const double big = 100000;

        bool cutLeft = slot.Left < viewport.Left - 0.5;
        bool cutRight = slot.Right > viewport.Right + 0.5;
        bool cutTop = slot.Top < viewport.Top - 0.5;
        bool cutBottom = slot.Bottom > viewport.Bottom + 0.5;

        if (viewport.Width <= 0 || viewport.Height <= 0 || width <= 0 || height <= 0 ||
            (cutLeft && cutRight) || (cutTop && cutBottom))
        {
            presenter.Clip = null;
            return null;
        }

        if (!cutLeft && !cutRight && !cutTop && !cutBottom)
        {
            presenter.Clip = null;
            return null;   // 卡压根没被切：浮层终点本来就与卡一致
        }

        double left = cutLeft ? viewport.Left - slot.X : -big;
        double right = cutRight ? viewport.Right - slot.X : big;
        double top = cutTop ? viewport.Top - slot.Y : -big;
        double bottom = cutBottom ? viewport.Bottom - slot.Y : big;

        // 起点：把要切的那条边推回浮层自己的边沿上（本地 0 或 width/height），非切侧那两条本来就巨框，跟着挪也还巨框
        var slide = new TranslateTransform
        {
            X = cutLeft ? -left : (cutRight ? width - right : 0),
            Y = cutTop ? -top : (cutBottom ? height - bottom : 0),
        };

        presenter.Clip = new RectangleGeometry
        {
            Rect = new Rect(left, top, right - left, bottom - top),
            Transform = slide,
        };
        return slide;
    }

    /// <summary>两矩形的交（Windows.Foundation.Rect 自己没有这一手）。</summary>
    public static Rect Intersect(Rect a, Rect b)
    {
        double left = Math.Max(a.Left, b.Left);
        double top = Math.Max(a.Top, b.Top);
        double right = Math.Min(a.Right, b.Right);
        double bottom = Math.Min(a.Bottom, b.Bottom);

        return right > left && bottom > top ? new Rect(left, top, right - left, bottom - top) : default;
    }
}
