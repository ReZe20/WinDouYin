using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace WinDouYin.Controls;

/// <summary>
/// 表情面板 SelectorBar 的轻量翻页动画：只动 Opacity 和 RenderTransform，
/// 不碰布局属性，所以不参与 measure/arrange，滚动位置也不会被动画改掉。
/// </summary>
internal static class TabPaneMotion
{
    private const int InMilliseconds = 180;
    private const int SlideMilliseconds = 300;

    /// <summary>
    /// 表情页和贴纸页互切：按设置页 SelectorBar + Frame 的同一观感，
    /// 旧页向左/右滑出、新页从另一侧滑入；调用方负责给容器加 Clip。
    /// </summary>
    public static Storyboard Slide(
        FrameworkElement incoming,
        TranslateTransform incomingShift,
        FrameworkElement outgoing,
        TranslateTransform outgoingShift,
        double distance,
        bool forward)
    {
        if (distance <= 0)
        {
            distance = 240;
        }

        incoming.Opacity = 1;
        incomingShift.X = forward ? distance : -distance;
        outgoing.Opacity = 1;
        outgoingShift.X = 0;

        var board = new Storyboard();
        Add(board, incomingShift, "X", incomingShift.X, 0, SlideMilliseconds, EasingMode.EaseOut);
        Add(board, outgoingShift, "X", 0, forward ? -distance : distance, SlideMilliseconds, EasingMode.EaseOut);
        board.Completed += (_, _) =>
        {
            outgoing.Visibility = Visibility.Collapsed;
            outgoing.Opacity = 1;
            outgoingShift.X = 0;
            incoming.Opacity = 1;
            incomingShift.X = 0;
        };
        return board;
    }

    /// <summary>同一页签容器内换内容（最近/收藏/热门/搜索之间）：只做一次轻淡入，不把整页藏掉。</summary>
    public static Storyboard Refresh(
        FrameworkElement pane,
        TranslateTransform shift,
        bool forward)
    {
        pane.Opacity = 0.72;
        shift.X = forward ? 7 : -7;

        var board = new Storyboard();
        Add(board, pane, "Opacity", 0.72, 1, InMilliseconds, EasingMode.EaseOut);
        Add(board, shift, "X", shift.X, 0, InMilliseconds, EasingMode.EaseOut);
        return board;
    }

    public static TranslateTransform ShiftOf(FrameworkElement element)
    {
        if (element.RenderTransform is TranslateTransform shift)
        {
            return shift;
        }

        shift = new TranslateTransform();
        element.RenderTransform = shift;
        return shift;
    }

    private static void Add(
        Storyboard board,
        DependencyObject target,
        string property,
        double from,
        double to,
        int milliseconds,
        EasingMode easing)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(milliseconds),
            EasingFunction = new CubicEase { EasingMode = easing },
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        board.Children.Add(animation);
    }
}
