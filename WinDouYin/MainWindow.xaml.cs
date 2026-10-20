using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;
using WinDouYin.Controls;
using WinDouYin.Native;
using WinDouYin.ViewModels;
using WinDouYin.Views;

namespace WinDouYin;

public sealed partial class MainWindow : Window
{
    /// <summary>标题栏区域重算的合拍器：拖拽缩放时每个 SizeChanged 都重算会带上一次 TransformToVisual（强制布局），
    /// 连续改动会把 resize 循环拖慢；等缩放停下来 120ms 再算一次就够——期间按钮短暂不可点无碍。</summary>
    private readonly DispatcherQueueTimer _titlebarSettle;

    // 缩放骤发取证：事件数 / 合成帧数 / 我们处理器自占耗时，爆完记一行到 startup.log
    private readonly DispatcherQueueTimer _resizeReport;
    private readonly Stopwatch _resizeClock = new();
    private int _resizeEvents;
    private int _resizeFrames;
    private long _resizeHandlerTicks;
    private bool _resizeFramesHooked;

    // 内容冻结框（见 UpdateNavFreeze）：拖拽期间导航内容钉在旧尺寸，只更新缩放变换
    private bool _navFrozen;
    private double _freezeW;
    private double _freezeH;

    // ── 诊断总闸：窗口尺寸变化路径上的"我们的代码"─────────────────────────
    // false = 拖拽/缩放窗口时，下列全部不跑：诊断量尺（帧计数/日志）、内容冻结框（UpdateNavFreeze）、
    // 舞台的缩放通知（NoteWindowResize）、标题栏续拍、登录面板随窗适配。
    // 只剩两件保命动作：标题栏命中区在拖拽停下算一次；视频元素把新尺寸应用一次。
    // 目的：回答"缩放卡顿到底是不是我们自己的代码造成的"——全关了还卡，就该去框架/机器侧找。
    internal static readonly bool ResizeWorkEnabled = false;

    public MainWindow()
    {
        InitializeComponent();
        App.Log("MW: XAML 已加载");
        AppWindow.Resize(new SizeInt32(1560, 980));

        var startup = AppPages.Find(((App)Application.Current).ViewModel.AppSettingsVM.StartupPage)
            ?? AppPages.StartupChoices[0];
        Nav.SelectedItem = FindNavItem(startup.Tag);
        ContentFrame.Navigate(startup.PageType);
        App.Log("MW: 起始站已导航 " + startup.PageType.Name);
        Nav.ItemInvoked += Nav_ItemInvoked;

        ExtendsContentIntoTitleBar = true;

        // 头像格要让位给系统那三颗按钮，RightInset 就是它们占掉的宽度。
        // 要在首帧布局之前定好，否则 Passthrough 量到的是挪位前的矩形。
        AccountBadgeHost.Margin = new Thickness(0, 0, AppWindow.TitleBar.RightInset + 12, 0);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;

        // 头像格点开的是账号菜单（AccountBadge 自己的 Flyout），菜单里"登录"那枚才喊到这里：开居中登录面板；
        // 登录成功后面板自己请我们收起
        AccountBadgeHost.LoginRequested += OnLoginRequested;
        AccountBadgeHost.MessagesRequested += OnMessagesRequested;
        MessagesLayer.ShareOpenRequested += OnShareOpenRequested;
        LoginOverlayPanel.DismissRequested += CloseLoginDialog;

        // 顶部搜索框：聚焦/输入给热搜建议，回车或点建议进搜索页
        TitleBarSearchBox.TextChanged += OnSearchTextChanged;
        TitleBarSearchBox.SuggestionChosen += OnSearchSuggestionChosen;
        TitleBarSearchBox.QuerySubmitted += OnSearchQuerySubmitted;
        TitleBarSearchBox.GotFocus += OnSearchBoxGotFocus;
        TitleBarSearchBox.LostFocus += OnSearchBoxLostFocus;
        RootLayout.Loaded += (_, _) => _ = EnsureHotSearchAsync();

        // 退出登录时消息面板不能还挂着上一个号的会话
        ((App)Application.Current).ViewModel.LoginVM.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LoginViewModel.IsLoggedIn)
                && !((App)Application.Current).ViewModel.LoginVM.IsLoggedIn)
            {
                MessagesSplit.IsPaneOpen = false;
                MessagesLayer.Reset();
            }
        };
        RootLayout.SizeChanged += (_, _) =>
        {
            if (!ResizeWorkEnabled)
            {
                return; // 诊断实验：窗口尺寸变化时我们的代码一律不跑（见 ResizeWorkEnabled）
            }

            // 让舞台知道窗口在动：缩放期间不做工作集修剪（那是一次同步页表活）
            long t0 = Stopwatch.GetTimestamp();
            MfStageControl.NoteWindowResize();
            UpdateNavFreeze();
            if (_loginDialogOpen)
            {
                FitLoginOverlay();
            }

            _resizeHandlerTicks += Stopwatch.GetTimestamp() - t0;
            NoteResizeBurst();

            // 标题栏命中区续拍：纵向拖动时标题栏尺寸不变、AppTitleBar.SizeChanged 不来，得由这里续
            _titlebarSettle.Stop();
            _titlebarSettle.Start();
        };
        _titlebarSettle = DispatcherQueue.CreateTimer();
        _titlebarSettle.Interval = TimeSpan.FromMilliseconds(120);
        _titlebarSettle.IsRepeating = false;
        _titlebarSettle.Tick += (_, _) => SetRegionsForCustomTitleBar();

        // 缩放骤发的帧率取证（见 NoteResizeBurst）：手停下来 400ms 记一行
        _resizeReport = DispatcherQueue.CreateTimer();
        _resizeReport.Interval = TimeSpan.FromMilliseconds(400);
        _resizeReport.IsRepeating = false;
        _resizeReport.Tick += (_, _) => ReportResizeBurst();
        AppTitleBar.Loaded += (_, _) => SetRegionsForCustomTitleBar();
        AppTitleBar.SizeChanged += (_, _) =>
        {
            _titlebarSettle.Stop();
            _titlebarSettle.Start();
        };

        // 沉浸态跨控件共享：舞台那颗按钮翻状态，这里收顶栏、藏侧边栏、亮左上角关闭按钮
        Chrome.ImmersiveChanged += ApplyImmersive;

        // 主窗口关掉时把小窗一起收掉：它挂着那条播放器，留着就成一个没有回处的窗口
        Closed += (_, _) => MiniPlayerWindow.Current?.CloseWithoutReturn();

        // 内置设置项不会被 MenuItemTemplate 套用，且自带 AnimatedIcon 会与竖排模板重复；换成竖排模板并清掉图标
        Nav.Loaded += (_, _) =>
        {
            if (Nav.SettingsItem is NavigationViewItem settingsItem)
            {
                settingsItem.Icon = null;
                settingsItem.ContentTemplate = (DataTemplate)Nav.Resources["SettingsItemTemplate"];
            }
        };
    }

    private object? FindNavItem(string tag)
    {
        foreach (var item in Nav.MenuItems.Concat(Nav.FooterMenuItems))
        {
            if (item is NavItem nav && nav.Tag == tag)
            {
                return item;
            }
        }
        return null;
    }

    private void Nav_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        var target = args.IsSettingsInvoked
            ? typeof(SettingsPage)
            : args.InvokedItem is NavItem item ? AppPages.Find(item.Tag)?.PageType : null;

        if (target is not null && ContentFrame.CurrentSourcePageType != target)
        {
            ContentFrame.Navigate(target);
        }
    }

    private bool _loginDialogOpen;

    private void OnLoginRequested() => _ = OpenLoginDialogAsync();

    private void OnMessagesRequested()
    {
        MessagesSplit.IsPaneOpen = true;
        _ = MessagesLayer.OpenAsync();
    }

    private void OnMessagesCloseClick(object? sender, EventArgs e) =>
        MessagesSplit.IsPaneOpen = false;

    // ===== 顶部搜索框 =====

    private IReadOnlyList<NativeHotSearch> _hotSearches = [];
    private bool _hotSearchLoading;
    // AutoSuggestBox 自身不拿焦点（焦点在内层 TextBox 上），它的 FocusState 一直是 Unfocused；
    // 面板开合只能靠这两个路由事件记账
    private bool _searchBoxFocused;

    private void OnSearchBoxGotFocus(object sender, RoutedEventArgs e)
    {
        _searchBoxFocused = true;
        // 焦点刚落到内层 TextBox 时开列表不可靠，等这一拍聚焦流程走完再摆
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_searchBoxFocused)
            {
                _ = EnsureHotSearchAsync();
            }
        });
    }

    private void OnSearchBoxLostFocus(object sender, RoutedEventArgs e) => _searchBoxFocused = false;

    /// <summary>热搜榜只取一次（进程内缓存）：搜索框聚焦时给建议，取不到就只留手输。</summary>
    private async Task EnsureHotSearchAsync()
    {
        if (_hotSearches.Count > 0 || _hotSearchLoading)
        {
            ShowSearchSuggestions(TitleBarSearchBox.Text);
            return;
        }

        _hotSearchLoading = true;
        try
        {
            // 签名与 65KB 报文解析都是同步活，扔线程池；回来再摆建议
            _hotSearches = await Task.Run(() => FeedService.Feed.HotSearchAsync(CancellationToken.None));
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 热搜取不到 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            _hotSearchLoading = false;
        }

        ShowSearchSuggestions(TitleBarSearchBox.Text);
    }

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            ShowSearchSuggestions(sender.Text);
        }
    }

    private void OnSearchSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is SearchSuggestion suggestion)
        {
            sender.Text = suggestion.Word;
        }
    }

    private void OnSearchQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        string keyword = (args.QueryText ?? string.Empty).Trim();
        if (keyword.Length == 0 && args.ChosenSuggestion is SearchSuggestion chosen)
        {
            keyword = chosen.Word.Trim();
        }

        if (keyword.Length == 0)
        {
            return;
        }

        sender.Text = keyword;
        sender.IsSuggestionListOpen = false;
        OpenSearch(keyword);
    }

    /// <summary>
    /// 空输入给热搜前 10；手输时最上面一条是"搜索这句话"，下面再列命中的热搜词。
    /// 热搜没取到也照样给手输那一条，面板不会因为榜单失败而整块不出现。
    /// </summary>
    private void ShowSearchSuggestions(string text)
    {
        if (!_searchBoxFocused)
        {
            return;
        }

        string query = (text ?? string.Empty).Trim();
        var items = new List<SearchSuggestion>();
        if (query.Length > 0)
        {
            items.Add(SearchSuggestion.ForQuery(query));
        }

        for (int i = 0; i < _hotSearches.Count && items.Count < 10; i++)
        {
            NativeHotSearch hot = _hotSearches[i];
            if (string.Equals(hot.Word, query, StringComparison.Ordinal)
                || (query.Length > 0 && !hot.Word.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            items.Add(SearchSuggestion.ForHot(hot.Word, i + 1, hot.HotValue));
        }

        TitleBarSearchBox.ItemsSource = items;
        TitleBarSearchBox.IsSuggestionListOpen = items.Count > 0;
    }

    private void OpenSearch(string keyword)
    {
        if (ContentFrame.CurrentSourcePageType == typeof(SearchPage) && ContentFrame.Content is SearchPage page)
        {
            page.Search(keyword);
            return;
        }

        if (!ContentFrame.Navigate(typeof(SearchPage), keyword))
        {
            MfLog.Write("app: 搜索页导航失败 " + keyword);
        }
    }

    /// <summary>聊天里点分享卡：取这条视频的详情，在主窗口 ContentFrame 中导航到 SharedVideoPage。</summary>
    private async void OnShareOpenRequested(object? sender, ShareOpenEventArgs e)
    {
        if (e.VideoId.Length == 0)
        {
            return;
        }

        try
        {
            (WinDouYin.Native.NativeCard? card, bool takenDown) = await FeedService.Feed.VideoDetailProbeAsync(e.VideoId, CancellationToken.None);
            if (takenDown)
            {
                // 下架/不存在：multi/aweme/detail 只回一个空数组。进详情页照样能看来源评论，视频位置放占位。
                MessagesSplit.IsPaneOpen = false;
                if (!ContentFrame.Navigate(
                        typeof(SharedVideoPage),
                        new SharedVideoArgs(VideoEntry.TakenDown(e.VideoId), e.ReviewArgs, e.Context)))
                {
                    await ShowShareErrorAsync("主窗口没能导航到视频页");
                }

                return;
            }

            if (card is null)
            {
                await ShowShareErrorAsync("详情接口没取到这条视频（id=" + e.VideoId + ")");
                return;
            }

            MessagesSplit.IsPaneOpen = false;
            if (!ContentFrame.Navigate(
                    typeof(SharedVideoPage),
                    new SharedVideoArgs(VideoEntry.From(card!), e.ReviewArgs, e.Context)))
            {
                await ShowShareErrorAsync("主窗口没能导航到视频页");
            }
        }
        catch (Exception ex)
        {
            await ShowShareErrorAsync(ex.GetType().Name + " · " + ex.Message);
        }
    }

    private async Task ShowShareErrorAsync(string message)
    {
        try
        {
            var dialog = new ContentDialog
            {
                Title = "打不开这条视频",
                Content = message,
                CloseButtonText = "知道了",
                XamlRoot = RootLayout.XamlRoot,
            };
            await dialog.ShowAsync();
        }
        catch
        {
            // 已经有别的 ContentDialog 开着时不抢
        }
    }

    /// <summary>
    /// 登录面板 = 默认样式的 ContentDialog。开门前只做两件事之外的两个小动作：
    /// ① 默认的 ContentDialogMaxWidth 是 548，会把面板憋小——按窗口预算放开（只动尺寸，观感保持系统默认）；
    /// ② 每次打开重挂一张码（LoginPanel.Restart，上一张多半已过期）。
    /// </summary>
    private async Task OpenLoginDialogAsync()
    {
        if (_loginDialogOpen)
        {
            return;
        }

        _loginDialogOpen = true;
        LoginDialog.Resources["ContentDialogMaxWidth"] = Math.Max(600, RootLayout.ActualWidth - 160);
        if (LoginDialog.XamlRoot is null)
        {
            LoginDialog.XamlRoot = RootLayout.XamlRoot;
        }

        FitLoginOverlay();
        LoginOverlayPanel.Restart();
        try
        {
            await LoginDialog.ShowAsync();
        }
        catch (Exception ex)
        {
            App.Log("登录面板没弹出来：" + ex.Message);
        }
        finally
        {
            // 面板收场统一走这儿：停轮询、放掉这一趟
            _loginDialogOpen = false;
            LoginOverlayPanel.Cancel();
        }
    }

    private void CloseLoginDialog()
    {
        if (_loginDialogOpen)
        {
            LoginDialog.Hide();
        }
    }

    /// <summary>登录卡片比例 726:483：按窗口留边给预算，小窗就再等比缩（FitTo 里封顶 1:1）。</summary>
    private void FitLoginOverlay()
    {
        LoginOverlayPanel.FitTo(
            Math.Max(360, RootLayout.ActualWidth - 240),
            Math.Max(260, RootLayout.ActualHeight - 200));
    }

    private void OnLoginEscInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_loginDialogOpen)
        {
            return;
        }

        args.Handled = true;
        CloseLoginDialog();
    }

    /// <summary>
    /// 缩放骤发的帧率取证：事件数、合成帧数（CompositionTarget.Rendering）、我们处理器自占耗时，
    /// 一并记到 startup.log。fps 低而自占可忽略 → 重的不是我们的代码，得从渲染/框架侧找。
    /// </summary>
    private void NoteResizeBurst()
    {
        _resizeEvents++;
        if (!_resizeFramesHooked)
        {
            _resizeFramesHooked = true;
            _resizeClock.Restart();
            CompositionTarget.Rendering += OnResizeFrame;
        }

        _resizeReport.Stop();
        _resizeReport.Start();
    }

    private void OnResizeFrame(object? sender, object e) => _resizeFrames++;

    private void ReportResizeBurst()
    {
        if (_resizeFramesHooked)
        {
            CompositionTarget.Rendering -= OnResizeFrame;
            _resizeFramesHooked = false;
        }

        double ms = _resizeClock.Elapsed.TotalMilliseconds;
        _resizeClock.Reset();
        double fps = ms > 1 ? _resizeFrames * 1000.0 / ms : 0;
        double selfMs = _resizeHandlerTicks * 1000.0 / Stopwatch.Frequency;
        string page = ContentFrame.CurrentSourcePageType?.Name ?? "?";
        App.Log($"缩放骤发：页面 {page} · 事件 {_resizeEvents} · 帧 {_resizeFrames} · 时长 {ms:F0}ms · fps {fps:F0} · 处理器自占 {selfMs:F1}ms");

        // 手停稳了（本计时器就是"安静 400ms"）：冻结框解冻，整棵树在最终尺寸上真落位
        UnfreezeNav();
        _resizeEvents = 0;
        _resizeFrames = 0;
        _resizeHandlerTicks = 0;
    }

    /// <summary>
    /// 拖拽缩放期间的内容冻结框：把导航内容钉在第一拍量到的尺寸上，之后只更新缩放变换——
    /// NavigationView 里的整棵树（两页乒乓、视频面、信息区、控制条）不再逐帧重排重渲。
    /// 观感就是浏览器式的：窗口先跟手，内容拉伸着等，手停 400ms 后真落位。
    /// </summary>
    private void UpdateNavFreeze()
    {
        double availW = Math.Max(1, RootLayout.ActualWidth);
        double availH = Math.Max(1, RootLayout.ActualHeight - AppTitleBar.ActualHeight);

        if (!_navFrozen)
        {
            double w = NavFreeze.ActualWidth;
            double h = NavFreeze.ActualHeight;
            if (w < 1 || h < 1)
            {
                return;
            }

            _navFrozen = true;
            _freezeW = w;
            _freezeH = h;
            NavFreeze.HorizontalAlignment = HorizontalAlignment.Left;
            NavFreeze.VerticalAlignment = VerticalAlignment.Top;
            NavFreeze.Width = w;
            NavFreeze.Height = h;
            NavFreeze.RenderTransform = new ScaleTransform();
        }

        if (NavFreeze.RenderTransform is ScaleTransform scale)
        {
            scale.ScaleX = availW / _freezeW;
            scale.ScaleY = availH / _freezeH;
        }
    }

    /// <summary>缩放骤发结束（或从未开始）：冻结框解冻，整棵树在最终尺寸上真落一次位。</summary>
    private void UnfreezeNav()
    {
        if (!_navFrozen)
        {
            return;
        }

        _navFrozen = false;
        NavFreeze.Width = double.NaN;
        NavFreeze.Height = double.NaN;
        NavFreeze.HorizontalAlignment = HorizontalAlignment.Stretch;
        NavFreeze.VerticalAlignment = VerticalAlignment.Stretch;
        NavFreeze.RenderTransform = null;
    }

    /// <summary>进出沉浸的时长：一眼看得出是"滑过去"，又不拖沓。</summary>
    private const double ImmersiveMilliseconds = 220;

    /// <summary>顶栏高度，与 XAML 里 AppTitleBar.Height 一致：折叠动画要从它算起。</summary>
    private const double TitleBarHeight = 48;

    /// <summary>侧边栏宽度，与 XAML 里 Nav.OpenPaneLength 一致。</summary>
    private const double PaneWidth = 72;

    /// <summary>
    /// 沉浸（程序内全屏）：顶栏收掉、侧边栏滑出屏，左上角亮一颗关闭按钮。两边都不硬切。
    /// 退沉浸时顺手把"真全屏"也退了：全屏是"窗口满屏 + 收栏"合起来才算视频全屏，
    /// 光把栏放回来、窗口还满着，看着就是没退出（Esc 与左上角关闭按钮都走这条）。
    /// </summary>
    private void ApplyImmersive(bool on)
    {
        if (on)
        {
            EnterImmersive();
        }
        else
        {
            Chrome.LeaveFullscreen(AppWindow);
            ExitImmersive();
        }
    }

    /// <summary>
    /// 进沉浸：顶栏高度 48→0（内容跟着长高）、侧边栏滑出屏外。
    /// 滑法是给 NavFreeze（内容那一层）加宽 72 再整体左移 72：门滑出屏、内容原地长大到满宽。
    /// 动画跑完才真 IsPaneVisible=false，所以收尾这一下不跳。
    /// </summary>
    private void EnterImmersive()
    {
        ImmersiveCloseButton.Visibility = Visibility.Visible;

        double width = NavFreeze.ActualWidth;
        bool slide = width > 1;
        if (slide)
        {
            NavFreeze.HorizontalAlignment = HorizontalAlignment.Left;
            NavFreeze.Width = width;
            NavFreeze.RenderTransform = new TranslateTransform();
        }

        var board = new Storyboard();
        AnimateDependent(board, AppTitleBar, "Height", TitleBarHeight, 0, ImmersiveMilliseconds);
        AnimateDependent(board, AppTitleBar, "Opacity", 1, 0, ImmersiveMilliseconds * 0.6);
        if (slide)
        {
            AnimateDependent(board, NavFreeze, "Width", width, width + PaneWidth, ImmersiveMilliseconds);
            AnimateDependent(board, (TranslateTransform)NavFreeze.RenderTransform, "X", 0, -PaneWidth, ImmersiveMilliseconds);
        }

        board.Completed += (_, _) =>
        {
            // 先 Stop 把动画时钟摘掉：HoldEnd 会一直压着 Height/Opacity，后面的显式赋值落不下去
            board.Stop();
            AppTitleBar.Visibility = Visibility.Collapsed;
            AppTitleBar.Opacity = 1;
            AppTitleBar.Height = TitleBarHeight;
            Nav.IsPaneVisible = false;
            ResetNavSlide();
            SetRegionsForCustomTitleBar();
        };
        board.Begin();
    }

    /// <summary>
    /// 退沉浸：同一条曲线倒着放。先把冻结框摆成"门在屏外"的样子（宽 +72、左移 72）再把门放回来——
    /// 门回来这一下不会让画面宽度变，然后才动画滑回原位。
    /// </summary>
    private void ExitImmersive()
    {
        ImmersiveCloseButton.Visibility = Visibility.Collapsed;

        AppTitleBar.Visibility = Visibility.Visible;
        AppTitleBar.Height = 0;
        AppTitleBar.Opacity = 0;

        double width = NavFreeze.ActualWidth;
        bool slide = width > 1;
        if (slide)
        {
            NavFreeze.HorizontalAlignment = HorizontalAlignment.Left;
            NavFreeze.Width = width + PaneWidth;
            NavFreeze.RenderTransform = new TranslateTransform { X = -PaneWidth };
            Nav.IsPaneVisible = true;
        }

        var board = new Storyboard();
        AnimateDependent(board, AppTitleBar, "Height", 0, TitleBarHeight, ImmersiveMilliseconds);
        AnimateDependent(board, AppTitleBar, "Opacity", 0, 1, ImmersiveMilliseconds * 0.6);
        if (slide)
        {
            AnimateDependent(board, NavFreeze, "Width", width + PaneWidth, width, ImmersiveMilliseconds);
            AnimateDependent(board, (TranslateTransform)NavFreeze.RenderTransform, "X", -PaneWidth, 0, ImmersiveMilliseconds);
        }

        board.Completed += (_, _) =>
        {
            board.Stop();
            AppTitleBar.Height = TitleBarHeight;
            AppTitleBar.Opacity = 1;
            ResetNavSlide();
            SetRegionsForCustomTitleBar();
        };
        board.Begin();
    }

    /// <summary>冻结框归位（与 UnfreezeNav 同一套）：宽高清空、变换摘掉，回到常规布局。</summary>
    private void ResetNavSlide()
    {
        NavFreeze.Width = double.NaN;
        NavFreeze.HorizontalAlignment = HorizontalAlignment.Stretch;
        NavFreeze.RenderTransform = null;
    }

    /// <summary>挂一段补间：Width/Height 这类布局属性必须开 EnableDependentAnimation，否则动画不动。</summary>
    private static void AnimateDependent(Storyboard board, DependencyObject target, string property, double from, double to, double milliseconds)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(milliseconds),
            EnableDependentAnimation = true,
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        board.Children.Add(animation);
    }

    private void OnImmersiveCloseClick(object sender, RoutedEventArgs e) => Chrome.SetImmersive(false);

    /// <summary>沉浸态下 Esc 等同那颗关闭按钮；不在沉浸态就不管（加速器挂在这颗按钮上，收起时它也够不着）。</summary>
    private void OnImmersiveEscInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!Chrome.Immersive)
        {
            return;
        }

        args.Handled = true;
        Chrome.SetImmersive(false);
    }

    private void SetRegionsForCustomTitleBar()
    {
        double scale = RootLayout.XamlRoot.RasterizationScale;

        // 顶栏在场：挖搜索框与账号格两颗；沉浸态顶栏收掉了，只剩左上角那颗关闭按钮要吃点击
        var clickable = new List<RectInt32>();
        if (AppTitleBar.Visibility == Visibility.Visible)
        {
            clickable.Add(RectOf(TitleBarSearchBox, scale));
            clickable.Add(RectOf(AccountBadgeHost, scale));
        }
        else
        {
            clickable.Add(RectOf(ImmersiveCloseButton, scale));
        }

        // 标题栏整条是非客户区（拖动区），凡是要点的控件都得逐个挖成 Passthrough，
        // 少挖一个就是"看得见但点不动"，按下变成拖窗口。
        InputNonClientPointerSource.GetForWindowId(AppWindow.Id).SetRegionRects(
            NonClientRegionKind.Passthrough,
            [.. clickable]);
    }

    private static RectInt32 RectOf(FrameworkElement element, double scale)
    {
        Windows.Foundation.Rect bounds = element.TransformToVisual(null).TransformBounds(
            new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));

        return new RectInt32(
            (int)Math.Round(bounds.X * scale),
            (int)Math.Round(bounds.Y * scale),
            (int)Math.Round(bounds.Width * scale),
            (int)Math.Round(bounds.Height * scale));
    }
}

public sealed class NavItem
{
    public string TextKey { get; set; } = "";
    public string Text => Strings.Get(TextKey);
    public string Glyph { get; set; } = "";
    public string Tag { get; set; } = "";
}
