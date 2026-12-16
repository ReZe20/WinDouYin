using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;
using WinDouYin.ViewModels;
using WinRT.Interop;

namespace WinDouYin;

/// <summary>
/// 首次使用向导 / 从设置重新打开的初始化向导。独立窗口承载，不把步骤塞进主导航。
/// 完成后由 App 创建/切回主窗再关闭本窗，避免首启时最后一个窗口先关闭导致事件循环退出。
/// </summary>
internal sealed partial class OnboardingWindow : Window
{
    private readonly SettingsViewModel _viewModel;
    private readonly bool _rerun;
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _allowClose;
    private bool _closing;
    private bool _finishing;
    private bool _closed;
    private bool _loginActive;
    private int _lastStepIndex;
    private Storyboard? _stepTransition;
    private Storyboard? _heroTransition;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    public OnboardingViewModel VM { get; }

    public OnboardingWindow(SettingsViewModel viewModel, bool rerun = false)
    {
        _viewModel = viewModel;
        _rerun = rerun;
        VM = new OnboardingViewModel(viewModel);
        InitializeComponent();
        LoginOverlayPanel.UseInlineLayout();

        Root.RequestedTheme = AppThemes.Resolve(VM.Settings.EffectiveTheme);
        VM.StepChanged += OnStepChanged;
        VM.PropertyChanged += OnWizardPropertyChanged;
        ContentScroll.SizeChanged += OnContentSizeChanged;

        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        SetTitleBar(AppTitleBar);
        ResizeForPrimaryDisplay();

        AppWindow.Closing += OnClosing;
        Closed += OnClosed;
        Root.Loaded += OnRootLoaded;
        Root.SizeChanged += OnRootSizeChanged;
    }

    public Task<bool> WaitForResultAsync() => _result.Task;

    /// <summary>调用方已完成主窗/重开路径交接后再关窗；此路径不再拦截 Closing 去做取消落盘。</summary>
    public void CloseAfterHandoff()
    {
        _allowClose = true;
        if (!_closed)
        {
            Close();
        }
    }

    private void OnAccentFlyoutOpened(object sender, object args)
    {
        App.ApplyFlyoutTheme(sender, args);
        AccentPicker.Color = VM.Settings.AccentPreviewBrush.Color;
    }

    private void OnUseSystemAccent(object sender, RoutedEventArgs args)
    {
        VM.Settings.AccentFollowSystem = true;
        AccentFlyout.Hide();
    }

    private void OnApplyAccent(object sender, RoutedEventArgs args)
    {
        VM.Settings.AccentColor = AccentPicker.Color;
        VM.Settings.AccentFollowSystem = false;
        AccentFlyout.Hide();
    }

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        UpdateResponsiveLayout(Root.ActualWidth);
        NextButton.Focus(FocusState.Programmatic);
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveLayout(e.NewSize.Width);
    }

    private void OnStepChanged(OnboardingStep step)
    {
        int currentStepIndex = (int)step;
        AnimateStepTransition(currentStepIndex > _lastStepIndex);
        if (currentStepIndex > 0)
        {
            AnimateHeroTransition(currentStepIndex > _lastStepIndex);
        }
        else if (_lastStepIndex > 0)
        {
            AnimateHeroTransition(false);
            WelcomeAppIcon.Play();
        }

        _lastStepIndex = currentStepIndex;
        ContentScroll.ChangeView(null, 0, null, disableAnimation: true);
        NextButton.Focus(FocusState.Programmatic);
        UpdateLoginPanel();
    }

    private void OnWizardPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(OnboardingViewModel.IsLoggedIn))
        {
            UpdateLoginPanel();
        }
    }

    private bool NeedsLoginPanel => VM.IsLogin && !VM.IsLoggedIn && !_closing && !_closed && !_finishing;

    private void UpdateLoginPanel()
    {
        if (NeedsLoginPanel)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!NeedsLoginPanel || _loginActive) return;
                _loginActive = true;
                FitLoginPanel();
                LoginOverlayPanel.Restart();
            });
        }
        else if (_loginActive)
        {
            _loginActive = false;
            LoginOverlayPanel.Cancel();
        }
    }

    private void OnContentSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_loginActive) FitLoginPanel();
    }

    private void FitLoginPanel()
    {
        double width = ContentScroll.ActualWidth - ContentScroll.Padding.Right - SignInCard.Padding.Left - SignInCard.Padding.Right - 2;
        LoginOverlayPanel.FitTo(Math.Max(290, width), Math.Max(220, ContentScroll.ActualHeight - 120));
    }

    private void AnimateHeroTransition(bool movingForward)
    {
        _heroTransition?.Stop();
        HeroTransitionHost.Opacity = 1;
        HeroSlideTransform.X = 0;

        if (HeroPanel.Visibility != Visibility.Visible
            || !_viewModel.AppSettingsVM.PageTransitions
            || !new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            return;
        }

        double direction = movingForward ? 1 : -1;
        HeroTransitionHost.Opacity = 0.5;
        HeroSlideTransform.X = direction * 24;

        var slide = new DoubleAnimation
        {
            From = direction * 24,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(220),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(slide, HeroSlideTransform);
        Storyboard.SetTargetProperty(slide, nameof(TranslateTransform.X));

        var fade = new DoubleAnimation
        {
            From = 0.5,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(180),
        };
        Storyboard.SetTarget(fade, HeroTransitionHost);
        Storyboard.SetTargetProperty(fade, nameof(UIElement.Opacity));

        var transition = new Storyboard();
        transition.Children.Add(slide);
        transition.Children.Add(fade);
        _heroTransition = transition;
        transition.Begin();
    }

    private void AnimateStepTransition(bool movingForward)
    {
        _stepTransition?.Stop();
        WizardPageHost.Opacity = 1;
        StepSlideTransform.X = 0;

        if (!_viewModel.AppSettingsVM.PageTransitions
            || !new Windows.UI.ViewManagement.UISettings().AnimationsEnabled)
        {
            return;
        }

        double direction = movingForward ? 1 : -1;
        WizardPageHost.Opacity = 0.5;
        StepSlideTransform.X = direction * 24;

        var slide = new DoubleAnimation
        {
            From = direction * 24,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(220),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(slide, StepSlideTransform);
        Storyboard.SetTargetProperty(slide, nameof(TranslateTransform.X));

        var fade = new DoubleAnimation
        {
            From = 0.5,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(180),
        };
        Storyboard.SetTarget(fade, WizardPageHost);
        Storyboard.SetTargetProperty(fade, nameof(UIElement.Opacity));

        var transition = new Storyboard();
        transition.Children.Add(slide);
        transition.Children.Add(fade);
        _stepTransition = transition;
        transition.Begin();
    }

    private void OnPlaybackPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string tag })
        {
            VM.SelectPlaybackPreset(tag);
        }
    }

    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        if (!_finishing && !_closing)
        {
            VM.Back();
        }
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (_finishing || _closing)
        {
            return;
        }

        if (VM.IsLastStep)
        {
            _ = CompleteAsync();
            return;
        }

        VM.Advance();
    }

    private void OnSkipClick(object sender, RoutedEventArgs e)
    {
        if (!_finishing && !_closing)
        {
            _ = CompleteAsync();
        }
    }

    private async Task CompleteAsync()
    {
        if (_finishing || _closing || _closed) return;
        _finishing = true;
        SaveError.IsOpen = false;
        WizardPageHost.IsHitTestVisible = false;
        NextButton.IsEnabled = SkipButton.IsEnabled = false;
        try
        {
            UpdateLoginPanel();
            if (await _viewModel.FlushAsync(completeOnboarding: !_rerun))
            {
                _result.TrySetResult(true);
                App.Log("onboarding: 向导已完成");
                return;
            }
        }
        catch (Exception ex)
        {
            App.Log("onboarding: 完成落盘失败：" + ex.Message);
        }

        if (_closed) return;
        _finishing = false;
        WizardPageHost.IsHitTestVisible = true;
        NextButton.IsEnabled = SkipButton.IsEnabled = true;
        SaveError.IsOpen = true;
        UpdateLoginPanel();
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose)
        {
            return;
        }

        args.Cancel = true;
        if (_closing || _finishing)
        {
            return;
        }

        _closing = true;
        _ = CloseWithoutFinishingAsync();
    }

    private async Task CloseWithoutFinishingAsync()
    {
        try
        {
            UpdateLoginPanel();
            if (!await _viewModel.FlushAsync())
            {
                App.Log("onboarding: 关闭前未能保存设置");
            }
        }
        catch (Exception ex)
        {
            App.Log("onboarding: 关闭前落盘失败：" + ex.Message);
        }
        finally
        {
            _result.TrySetResult(false);
            _allowClose = true;
            Close();
        }
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _closed = true;
        UpdateLoginPanel();
        VM.StepChanged -= OnStepChanged;
        VM.PropertyChanged -= OnWizardPropertyChanged;
        ContentScroll.SizeChanged -= OnContentSizeChanged;
        VM.Dispose();
        _result.TrySetResult(false);
    }

    private void CenterOnPrimaryDisplay()
    {
        try
        {
            DisplayArea area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            RectInt32 work = area.WorkArea;
            AppWindow.Move(new PointInt32(
                work.X + (work.Width - AppWindow.Size.Width) / 2,
                work.Y + (work.Height - AppWindow.Size.Height) / 2));
        }
        catch
        {
            // 摆位失败不挡开窗
        }
    }

    private void ResizeForPrimaryDisplay()
    {
        try
        {
            DisplayArea area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            RectInt32 workArea = area.WorkArea;
            uint dpi = GetDpiForWindow(WindowNative.GetWindowHandle(this));
            double scale = dpi == 0 ? 1 : dpi / 96d;
            int margin = (int)Math.Ceiling(32 * scale);
            AppWindow.Resize(new SizeInt32(
                Math.Min((int)Math.Round(1080 * scale), workArea.Width - margin * 2),
                Math.Min((int)Math.Round(720 * scale), workArea.Height - margin * 2)));
            CenterOnPrimaryDisplay();
        }
        catch
        {
            AppWindow.Resize(new SizeInt32(1080, 720));
            CenterOnPrimaryDisplay();
        }
    }

    private void UpdateResponsiveLayout(double width)
    {
        bool showHeroPanel = width >= 1000 && Root.ActualHeight >= 520;
        StepPips.Visibility = width >= 460 ? Visibility.Visible : Visibility.Collapsed;
        LeftColumn.Width = showHeroPanel ? new GridLength(0.86, GridUnitType.Star) : new GridLength(0);
        LeftColumn.MinWidth = 0;
        ColumnGutter.Width = showHeroPanel ? new GridLength(24) : new GridLength(0);
        HeroPanel.Visibility = showHeroPanel ? Visibility.Visible : Visibility.Collapsed;
    }
}
