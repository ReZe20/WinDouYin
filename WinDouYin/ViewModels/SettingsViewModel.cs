
using WinDouYin.Contracts;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using WinDouYin.Models;
using WinDouYin.Service;

namespace WinDouYin.ViewModels;

/// <summary>
/// 全应用唯一的设置视图模型，由 App 构造时创建；各页面从 App 取同一实例，
/// 因此任何子 VM 的属性变化都会触发自动保存，设置页与功能页天然同步。
/// </summary>
public partial class SettingsViewModel : ObservableObject
{
    // ==== 持久化 ====
    private readonly IConfigService _configService;
    private AppSettings _settings = new();
    private CancellationTokenSource? _saveCts;
    private readonly TimeSpan _saveDelay = TimeSpan.FromMilliseconds(500);
    private readonly SemaphoreSlim _saveSemaphore = new(1, 1);
    private int _saveGuard;

    // ==== 批量守卫 ====
    private bool _isBatchUpdating;
    private bool _initialized;

    // ==== 子 VM ====
    public AppSettingsViewModel AppSettingsVM { get; } = new();

    /// <summary>登录态不参与 settings.json 的防抖保存：它落在 session.cookies.json，由扫码流程自己写。</summary>
    public LoginViewModel LoginVM { get; } = new();

    /// <summary>右上角通知面板的账（未读角标 + 分页列表）。不落 settings.json，全是服务端读回来的。</summary>
    public NoticesViewModel NoticesVM { get; } = new();

    /// <summary>右侧消息面板的账（会话列表 + 聊天窗）。放全局是因为标题栏头像角标要读它的总未读，
    /// 面板没开也要有数；面板那一头只是用同一份。</summary>
    public MessagesViewModel MessagesVM { get; }

    /// <summary>这个安装已完成的首次向导版本；由 settings.json 单独保存，不混进 AppSettingsVM/预设。</summary>
    public int OnboardingVersion { get; private set; }

    /// <summary>是否需要自动进入首次向导：只认版本标记，不认 settings.json 是否存在（本类会先写默认文件）。</summary>
    public bool RequiresOnboarding => OnboardingVersion < AppSettings.CurrentOnboardingVersion;

    /// <summary>
    /// 设置页里那枚"添加账号"喊宿主开登录面板（MCP 接入记录的账号菜单用）。
    /// 页面只报事件、不认识窗口：与标题栏头像格 <c>AddAccountRequested</c> 同一扇门、同一个处理器。
    /// </summary>
    public event Action? AddAccountRequested;

    public void RequestAddAccount() => AddAccountRequested?.Invoke();

    private void ApplyDiskCache()
    {
        VideoDiskCache.Enabled = AppSettingsVM.VideoDiskCache;
#if !HAS_UNO
        if (Controls.NativeStageBackend.Enabled)
            PlaybackCachePrefetch.SetEnabled(AppSettingsVM.VideoDiskCache);
#endif
    }

    public SettingsViewModel(IConfigService configService)
    {
        _configService = configService;
        MessagesVM = new MessagesViewModel(AppSettingsVM);

        // 任意子 VM 的属性变化都触发保存
        AppSettingsVM.PropertyChanged += OnSubViewModelPropertyChanged;
    }

    private void OnSubViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 磁盘缓存开关要立刻生效，不等 500ms 防抖落盘（批量装载时由 ApplySettingsToViewModels 统一对齐）
        if (e.PropertyName == nameof(AppSettingsViewModel.VideoDiskCache))
        {
            ApplyDiskCache();
        }

        // 主页封面缓存同理：关了之后下一次解析就不落盘、也不读盘（已存在的文件留着）。
        if (e.PropertyName == nameof(AppSettingsViewModel.ProfileImageCache))
        {
            ImageDiskCache.Enabled = AppSettingsVM.ProfileImageCache;
        }

        if (e.PropertyName == nameof(AppSettingsViewModel.ProfileTabPrefetch))
        {
            ProfilePrefetch.Enabled = AppSettingsVM.ProfileTabPrefetch;
        }

        // 主题两格都要立刻换肤：卡面那档变了（含切到/离开「自定义」），
        // 或自定义档下展开区那格变了——真正翻哪一档一律由 EffectiveTheme 决定。
        // 批量装载（启动、重置设置）也会走到这里——那时窗口还没建，App.ApplyRuntimeTheme 自己会跳过。
        if (e.PropertyName is nameof(AppSettingsViewModel.Theme) or nameof(AppSettingsViewModel.AppDefaultTheme))
        {
            App.ApplyRuntimeTheme(AppSettingsVM.EffectiveTheme);
        }

        // 主题色（强调色）：两枚任意一枚变了就按「跟不跟随系统 + 自选色」重装一遍
        // （批量装载那一拍也会走到这里，启动时窗口还没建，AppAccent 自己会跳过合并直接落）
        if (e.PropertyName is nameof(AppSettingsViewModel.AccentFollowSystem) or nameof(AppSettingsViewModel.AccentColor))
        {
            AppAccent.Apply(AppSettingsVM.AccentTag);
        }

        if (_isBatchUpdating) return;

        // 在默认 / 游戏下动了设置：派生一份「自定义」把改动装进去（见 SettingsViewModel.Presets）
        if (IsPresetSettingProperty(e.PropertyName))
        {
            OnPresetSettingChanged();
        }

        _ = SaveAsync();
    }

    public async Task InitializeAsync()
    {
        // 幂等守卫：App 启动与页面首载都调本方法，第二次直接跳过
        if (_initialized) return;
        _initialized = true;

        _isBatchUpdating = true;
        _settings = await _configService.LoadAsync();
        OnboardingVersion = _settings.OnboardingVersion ?? 0;
        await LoadPresetsAsync();
        ApplySettingsToViewModels();
        _isBatchUpdating = false;

        await SaveAsync();
        OnPropertyChanged(string.Empty);
    }

    /// <summary>把 _settings 的当前值填充到所有子 VM。</summary>
    private void ApplySettingsToViewModels()
    {
        AppSettingsVM.LoadFrom(_settings);
        ApplyDiskCache();
        ImageDiskCache.Enabled = AppSettingsVM.ProfileImageCache;
        ProfilePrefetch.Enabled = AppSettingsVM.ProfileTabPrefetch;
    }

    private async Task SaveAsync()
    {
        if (_isBatchUpdating) return;

        // 守卫：同一时刻只允许一笔保存进入执行体，后续冗余调用静默丢弃
        if (Interlocked.Exchange(ref _saveGuard, 1) == 1) return;

        try
        {
            // 防抖：取消上一笔待写，500ms 内无新变化才落盘
            _saveCts?.Cancel();
            _saveCts = new CancellationTokenSource();
            var token = _saveCts.Token;

            try
            {
                await Task.Delay(_saveDelay, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await PersistSettingsAsync(completeOnboarding: false);
        }
        finally
        {
            Interlocked.Exchange(ref _saveGuard, 0);
        }
    }

    /// <summary>
    /// 关窗确认里勾了「记住此选项」又点了「退出程序」时用：那一拍进程马上就结束，
    /// 等不到 <see cref="SaveAsync"/> 的 500ms 防抖。这里取消待写、跳过延时，把当前 VM 值
    /// 直接写回模型并落盘；与防抖那笔共用同一把信号量，不会两笔对着同一个文件写。
    /// </summary>
    public Task<bool> FlushAsync(bool completeOnboarding = false)
    {
        if (_isBatchUpdating)
        {
            return Task.FromResult(false);
        }

        _saveCts?.Cancel();
        return PersistSettingsAsync(completeOnboarding);
    }

    private async Task<bool> PersistSettingsAsync(bool completeOnboarding)
    {
        await _saveSemaphore.WaitAsync();
        try
        {
            var snapshot = _settings;
            AppSettingsVM.SaveTo(snapshot);
            int version = completeOnboarding ? AppSettings.CurrentOnboardingVersion : OnboardingVersion;
            snapshot.OnboardingVersion = version;
            if (!await _configService.SaveAsync(snapshot))
            {
                snapshot.OnboardingVersion = OnboardingVersion;
                return false;
            }

            OnboardingVersion = version;
            await PersistActiveCustomPresetAsync();
            return true;
        }
        finally
        {
            _saveSemaphore.Release();
        }
    }
}
