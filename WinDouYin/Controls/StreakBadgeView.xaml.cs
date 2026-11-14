using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using WinDouYin.ViewModels;

namespace WinDouYin.Controls;

/// <summary>
/// 火花徽记宿主：同一条会话换档时先渐隐旧徽记，透明度到 0 的那一拍换内容，再渐显新的——
/// 天数/标签宽窄不同也不会看见跳变。第一次挂上来、列表容器回收换到别的会话都直换不做动画。
/// </summary>
public sealed partial class StreakBadgeView : UserControl
{
    private const int FadeOutMs = 120;
    private const int FadeInMs = 180;

    private Storyboard? _fade;
    private int _fadeGen;

    public static readonly DependencyProperty BadgeProperty = DependencyProperty.Register(
        nameof(Badge),
        typeof(StreakBadge),
        typeof(StreakBadgeView),
        new PropertyMetadata(null, static (sender, args) =>
            ((StreakBadgeView)sender).ApplyBadge((StreakBadge?)args.NewValue, (StreakBadge?)args.OldValue)));

    public StreakBadgeView()
    {
        InitializeComponent();
        // 被列表虚拟化收走又挂回来时，动画可能停在半路：以当前数据为准，别留着旧徽记。
        Loaded += (_, _) =>
        {
            _fadeGen++;
            _fade?.Stop();
            _fade = null;
            Face.Content = Badge;
            Face.Opacity = 1;
            Visibility = Badge?.Visibility ?? Visibility.Collapsed;
        };
    }

    public StreakBadge? Badge
    {
        get => (StreakBadge?)GetValue(BadgeProperty);
        set => SetValue(BadgeProperty, value);
    }

    private void ApplyBadge(StreakBadge? badge, StreakBadge? old)
    {
        _fadeGen++;
        _fade?.Stop();
        _fade = null;
        Visibility = badge?.Visibility ?? Visibility.Collapsed;

        // 只给"同一条会话真的换档"做过渡：容器回收换到别的会话时 OwnerId 不同，别在滚动里满屏闪。
        bool animate = old is not null && badge is not null
            && old.OwnerId == badge.OwnerId && !Equals(old.Source, badge.Source);
        if (!animate)
        {
            Face.Content = badge;
            Face.Opacity = 1;
            return;
        }

        int gen = _fadeGen;
        var fadeOut = new DoubleAnimation
        {
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(FadeOutMs)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fadeOut, Face);
        Storyboard.SetTargetProperty(fadeOut, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(fadeOut);
        storyboard.Completed += (_, _) =>
        {
            if (gen != _fadeGen)
            {
                return;
            }

            Face.Content = badge;
            var fadeIn = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(FadeInMs)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(fadeIn, Face);
            Storyboard.SetTargetProperty(fadeIn, "Opacity");
            var fadeInStoryboard = new Storyboard();
            fadeInStoryboard.Children.Add(fadeIn);
            _fade = fadeInStoryboard;
            fadeInStoryboard.Begin();
        };
        _fade = storyboard;
        storyboard.Begin();
    }
}
