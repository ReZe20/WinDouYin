using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinDouYin.Controls;
using WinDouYin.Models;
using WinDouYin.ViewModels;
using WinRT.Interop;

namespace WinDouYin;

/// <summary>
/// 首次使用向导 / 从设置重新打开的初始化向导 / 空实现时的安装插件页，作为可嵌入视图盖在主窗内容区上
/// （不再开独立窗口）。完成后抬 <see cref="Finished"/>，由主窗把这一层收掉。
/// 第一页是「安装取数后端插件」；空实现（<c>backendOnly</c>）时只显示这一页，按钮变成「稍后再说 / 进入应用」。
/// </summary>
internal sealed partial class OnboardingView : UserControl
{
    private readonly SettingsViewModel _viewModel;
    private readonly bool _rerun;
    private readonly bool _backendOnly;
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _finishing;
    private bool _done;
    private bool _loginActive;
    private int _lastStepIndex;
    private Storyboard? _stepTransition;
    private Storyboard? _heroTransition;

    private readonly LoginPanel LoginOverlayPanel;

    public OnboardingViewModel VM { get; }

    public event Action? Finished;

    public OnboardingView(SettingsViewModel viewModel, bool rerun = false, bool backendOnly = false)
    {
        _viewModel = viewModel;
        _rerun = rerun;
        _backendOnly = backendOnly;
        VM = new OnboardingViewModel(viewModel, OnboardingStep.Backend, backendOnly);
        InitializeComponent();
        LoginOverlayPanel = new LoginPanel();
        LoginOverlayPanel.UseInlineLayout();

        Root.RequestedTheme = AppThemes.Resolve(VM.Settings.EffectiveTheme);
        _lastStepIndex = (int)VM.Step;
        VM.StepChanged += OnStepChanged;
        VM.PropertyChanged += OnWizardPropertyChanged;
        ContentScroll.SizeChanged += OnContentSizeChanged;
        Root.Loaded += OnRootLoaded;
        Root.SizeChanged += OnRootSizeChanged;
        Unloaded += OnUnloaded;
    }

    public Task<bool> WaitForResultAsync() => _result.Task;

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
        if (!_backendOnly)
        {
            NextButton.Focus(FocusState.Programmatic);
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_done)
        {
            return;
        }

        VM.StepChanged -= OnStepChanged;
        VM.PropertyChanged -= OnWizardPropertyChanged;
        ContentScroll.SizeChanged -= OnContentSizeChanged;
        VM.Dispose();
        _done = true;
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveLayout(e.NewSize.Width);
    }

    private void OnStepChanged(OnboardingStep step)
    {
        int currentStepIndex = (int)step;
        bool forward = currentStepIndex > _lastStepIndex;
        AnimateStepTransition(forward);
        if (step != OnboardingStep.Backend)
        {
            AnimateHeroTransition(forward);
        }

        _lastStepIndex = currentStepIndex;
        ContentScroll.ChangeView(null, 0, null, disableAnimation: true);
        if (!_backendOnly)
        {
            NextButton.Focus(FocusState.Programmatic);
        }

        UpdateLoginPanel();
    }

    private void OnWizardPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(OnboardingViewModel.IsLoggedIn) or nameof(OnboardingViewModel.LoginFlowVisibility))
        {
            UpdateLoginPanel();
        }
    }

    private bool NeedsLoginPanel => VM.LoginFlowActive && !_finishing;

    private void UpdateLoginPanel()
    {
        if (NeedsLoginPanel)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!NeedsLoginPanel || _loginActive) return;
                _loginActive = true;
                LoginPluginItem? active = VM.LoginPlugins.FirstOrDefault(static p => p.IsLoginExpanded);
                if (active is not null)
                {
                    active.LoginContent = LoginOverlayPanel;
                }

                FitLoginPanel();
                // 向导登录列表里点「添加账号」/已登录后再点加号都是“再加一个号”：
                // 不标这一笔，LoginPanel.Restart 看到已登录就只显示「已登录: xx」不启动登录流程
                LoginOverlayPanel.BeginAddAccount();
                LoginOverlayPanel.Restart();
            });
        }
        else if (_loginActive)
        {
            _loginActive = false;
            LoginOverlayPanel.Cancel();
            foreach (LoginPluginItem item in VM.LoginPlugins)
            {
                if (ReferenceEquals(item.LoginContent, LoginOverlayPanel))
                {
                    item.LoginContent = null;
                }
            }
        }
    }

    private void OnContentSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (_loginActive) FitLoginPanel();
    }

    private void FitLoginPanel()
    {
        double width = ContentScroll.ActualWidth - ContentScroll.Padding.Right - 32 - 2;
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
        if (!_finishing)
        {
            VM.Back();
        }
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (_finishing)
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
        if (!_finishing)
        {
            _ = CompleteAsync();
        }
    }

    private async Task CompleteAsync()
    {
        if (_finishing || _done) return;
        _finishing = true;
        SaveError.IsOpen = false;
        WizardPageHost.IsHitTestVisible = false;
        NextButton.IsEnabled = SkipButton.IsEnabled = false;
        try
        {
            UpdateLoginPanel();
            if (await _viewModel.FlushAsync(completeOnboarding: !_rerun))
            {
                App.Log(_backendOnly ? "onboarding: 插件安装页已完成" : "onboarding: 向导已完成");
                FinishOnce();
                return;
            }
        }
        catch (Exception ex)
        {
            App.Log("onboarding: 完成落盘失败：" + ex.Message);
        }

        _finishing = false;
        WizardPageHost.IsHitTestVisible = true;
        NextButton.IsEnabled = SkipButton.IsEnabled = true;
        SaveError.IsOpen = true;
        UpdateLoginPanel();
    }

    private void FinishOnce()
    {
        if (_done)
        {
            return;
        }

        _done = true;
        VM.StepChanged -= OnStepChanged;
        VM.PropertyChanged -= OnWizardPropertyChanged;
        ContentScroll.SizeChanged -= OnContentSizeChanged;
        VM.Dispose();
        _result.TrySetResult(true);
        Finished?.Invoke();
    }

    private IntPtr WindowHandle =>
        Microsoft.UI.Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);

    private async void OnPickPluginFileClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
            picker.FileTypeFilter.Add(".zip");
            picker.FileTypeFilter.Add(".json");
            InitializeWithWindow.Initialize(picker, WindowHandle);
            StorageFile? file = await picker.PickSingleFileAsync();
            if (file is not null)
            {
                await VM.InstallBackendAsync(file.Path);
            }
        }
        catch (Exception ex)
        {
            App.Log("onboarding: 选插件文件失败 · " + ex.Message);
        }
    }

    private async void OnPickPluginFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowHandle);
            StorageFolder? folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                await VM.InstallBackendAsync(folder.Path);
            }
        }
        catch (Exception ex)
        {
            App.Log("onboarding: 选插件文件夹失败 · " + ex.Message);
        }
    }

    private async void OnAddAccountClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
        {
            LoginPluginItem? item = VM.LoginPlugins.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
            if (item is not null)
            {
                await VM.StartLoginAsync(item);
            }
        }
    }

    private Flyout? _logoutFlyout;

    private void OnAvatarPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is DependencyObject root && FindDescendant<FrameworkElement>(root, "RemoveAccountOverlay") is { } overlay)
        {
            overlay.Visibility = Visibility.Visible;
        }
    }

    private void OnAvatarPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is DependencyObject root && FindDescendant<FrameworkElement>(root, "RemoveAccountOverlay") is { } overlay)
        {
            overlay.Visibility = Visibility.Collapsed;
        }
    }

    private void OnLogoutFlyoutOpening(object? sender, object e)
    {
        if (sender is Flyout flyout)
        {
            _logoutFlyout = flyout;
        }
    }

    private void OnCancelLogoutClick(object sender, RoutedEventArgs e)
    {
        _logoutFlyout?.Hide();
    }

    private async void OnConfirmLogoutClick(object sender, RoutedEventArgs e)
    {
        _logoutFlyout?.Hide();
        if (sender is FrameworkElement { Tag: string id })
        {
            await VM.SignOutAsync(id);
        }
    }

    private static T? FindDescendant<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && match.Name == name)
            {
                return match;
            }

            T? nested = FindDescendant<T>(child, name);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private void OnLoginPluginsDragCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        if (sender.ItemsPanelRoot is null)
        {
            return;
        }

        var ordered = new List<LoginPluginItem>();
        foreach (UIElement child in sender.ItemsPanelRoot.Children)
        {
            if (child is FrameworkElement { DataContext: LoginPluginItem item })
            {
                ordered.Add(item);
            }
        }

        if (ordered.Count == VM.LoginPlugins.Count)
        {
            VM.SetLoginPluginOrder(ordered);
        }
    }

    private async void OnDeletePluginClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
        {
            await VM.UninstallBackendAsync(id);
        }
    }

    private async void OnActivateInstalledPluginClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id })
        {
            await VM.ActivateBackendAsync(id);
        }
    }

    private void OnOpenPluginFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            // 插件统一安装在用户插件目录（固定位置，不随当前生效插件变化）
            string root = DouyinBoot.UserPluginRoot;
            Directory.CreateDirectory(root);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{root}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            App.Log("onboarding: 打开插件目录失败 · " + ex.Message);
        }
    }

    private void OnPluginDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "安装插件";
            e.DragUIOverride.IsCaptionVisible = true;
        }
    }

    private async void OnPluginDrop(object sender, DragEventArgs e)
    {
        try
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                return;
            }

            IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            foreach (IStorageItem item in items)
            {
                if (item is StorageFile file
                    && (file.FileType.Equals(".zip", StringComparison.OrdinalIgnoreCase)
                        || file.Name.Equals("plugin.json", StringComparison.OrdinalIgnoreCase)))
                {
                    await VM.InstallBackendAsync(file.Path);
                    return;
                }

                if (item is StorageFolder folder)
                {
                    await VM.InstallBackendAsync(folder.Path);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("onboarding: 拖入插件失败 · " + ex.Message);
        }
    }

    private void UpdateResponsiveLayout(double width)
    {
        bool showHeroPanel = width >= 1000 && Root.ActualHeight >= 520;
        StepPips.Visibility = !_backendOnly && width >= 460 ? Visibility.Visible : Visibility.Collapsed;
        LeftColumn.Width = showHeroPanel ? new GridLength(0.86, GridUnitType.Star) : new GridLength(0);
        LeftColumn.MinWidth = 0;
        ColumnGutter.Width = showHeroPanel ? new GridLength(24) : new GridLength(0);
        HeroPanel.Visibility = showHeroPanel ? Visibility.Visible : Visibility.Collapsed;
    }
}
