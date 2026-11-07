using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace WinDouYin.Controls;

/// <summary>
/// 头像按钮的按压手感：按下去整体缩一圈（0.9），松开弹回——像被鼠标按下去的那一下。
/// 三个地方用：一级评论头像、回复卡头像、顶栏账号头像。
/// <para>
/// 缩小走的是 <see cref="ScaleTransform"/> 的 <c>ScaleX/ScaleY</c> 动画（变换在合成层做，不触发布局，
/// 缩的是绘制、占位不变，所以整行不会跟着抖）。**没有去掉系统那层按下底色**：它本来只比悬停深一档，
/// 去掉的话按下瞬间那圈 4px 光圈会"闪断"一下，反而更跳；这一档改的是"按下去的感觉"，
/// 主要反馈由缩小给出（§69）。
/// </para>
/// <para>
/// 键盘 Space/Enter 不缩：那是"按"不是"按下去的手感"，而且系统本来的焦点框已经能说明它在响应。
/// </para>
/// </summary>
public sealed partial class PressScaleButton : HandCursorButton
{
    /// <summary>按下去缩到多少。0.9 是"看得出被按了、又不至于让整行跳一下"的一档。</summary>
    private const double PressedScale = 0.9;

    /// <summary>缩下去 / 弹回来的时长（毫秒）：下去要快，回来稍慢一点才像有回弹。</summary>
    private const int DownMs = 70;
    private const int UpMs = 130;

    private readonly ScaleTransform _scale = new();
    private readonly Storyboard _shrink;
    private readonly Storyboard _grow;

    public PressScaleButton()
    {
        RenderTransformOrigin = new Point(0.5, 0.5);   // 以自己中心缩，不是从左上角缩
        RenderTransform = _scale;

        _shrink = BuildScale(PressedScale, DownMs);
        _grow = BuildScale(1, UpMs);
    }

    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        base.OnPointerPressed(e);
        Play(_shrink);
    }

    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        base.OnPointerReleased(e);
        Play(_grow);
    }

    /// <summary>按下后把指针拖出按钮、或系统把捕获收走：当成松手弹回，别卡在缩着的状态。</summary>
    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        Play(_grow);
    }

    protected override void OnPointerCanceled(PointerRoutedEventArgs e)
    {
        base.OnPointerCanceled(e);
        Play(_grow);
    }

    /// <summary>X/Y 两条一起动，缩的时候才是等比（只动一条会变成压扁）。</summary>
    private Storyboard BuildScale(double to, int milliseconds)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var board = new Storyboard();

        foreach (string path in new[] { "ScaleX", "ScaleY" })
        {
            var animation = new DoubleAnimation
            {
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
                EasingFunction = ease,
            };

            Storyboard.SetTarget(animation, _scale);
            Storyboard.SetTargetProperty(animation, path);
            board.Children.Add(animation);
        }

        return board;
    }

    private void Play(Storyboard board)
    {
        _shrink.Stop();
        _grow.Stop();
        board.Begin();
    }
}
