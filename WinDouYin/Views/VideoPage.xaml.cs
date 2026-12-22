
using WinDouYin.Contracts;
using WinDouYin.Controls;
using System.ComponentModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace WinDouYin.Views;

/// <summary>
/// 一条视频一整页的标准组件：舞台 + 信息区 + 右侧竖排 + 控制条都在 <see cref="Controls.MfStageControl"/> 里，
/// 页面只负责把一条 <see cref="VideoEntry"/> 接上去。推荐页和消息分享页共用这一套。
/// 这一页不是用 Frame 导航出来的，生命周期由宿主直接管（Bind / Standby / Suspend / Resume）。
/// </summary>
public sealed partial class VideoPage : Page, INotifyPropertyChanged
{
    /// <summary>键盘左右键/手柄左摇杆左右一次拨多少秒（按住会连发，跟系统按键重复走）。</summary>
    public const double SeekStepSeconds = 5;

    /// <summary>
    /// 手柄摇杆推到底时一次拨多少秒：摇杆那一档按推杆比例线性乘它（推一半＝一半速度），
    /// 动作绑在按键/十字键上时仍走固定档 <see cref="SeekStepSeconds"/>。
    /// </summary>
    public const double SeekStickMaxSeconds = 5;

    /// <summary>Shift + / Shift -、手柄右摇杆上下一次调多少音量（0~100 的档位）。</summary>
    public const int VolumeStep = 5;

    /// <summary>手柄滚评论：摇杆推到底一发滚多少像素；推一半按比例减半。</summary>
    public const double ScrollCommentsMaxStep = 150;

    /// <summary>手柄滚评论的最小一发（推杆刚过死区时也滚得动，只是慢）。</summary>
    public const double ScrollCommentsMinStep = 40;

    /// <summary>
    /// 主键区的 + / −（Win32 的 VK_OEM_PLUS / VK_OEM_MINUS）——WinRT 的 VirtualKey 枚举里没有这两项，
    /// 只能按数值认；数字小键盘那两枚才是枚举里的 Add / Subtract。
    /// </summary>
    private const VirtualKey OemPlusKey = (VirtualKey)187;
    private const VirtualKey OemMinusKey = (VirtualKey)189;

    private VideoEntry _entry = VideoEntry.Empty;
    private string _statusText = string.Empty;

    public VideoPage()
    {
        InitializeComponent();

        // 方向键在这一层先拦：Preview 一路从根往焦点元素走，先经过本页（见 OnPreviewKeyDown）。
        // 两页乒乓时两页都挂着这一手，谁在台上由 Standby 挡（幕外那页不说话）。
        AddHandler(PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown), true);

        Stage.Ended += (_, _) =>
        {
            MfLog.Write("app: 舞台 Ended 冒泡到 VideoPage");   // 临时探针（查"动图播完不推进"）
            Ended?.Invoke(this, EventArgs.Empty);
        };
        Stage.WheelRolled += (_, delta) => WheelRolled?.Invoke(this, delta);
        Stage.DragStarted += (_, _) => DragStarted?.Invoke(this, EventArgs.Empty);
        Stage.DragDelta += (_, e) => DragDelta?.Invoke(this, e);
        Stage.DragCompleted += (_, e) => DragCompleted?.Invoke(this, e);
        Stage.CommentsPaneChanged += (_, open) => CommentsPaneChanged?.Invoke(this, open);

        // 刻度条现在画在页面之外（宿主的 Host 上），它看不见舞台里的清屏那一档，
        // 所以清屏状态照其它舞台事件一样原样往上抛，由宿主拿去收/放自己那一列。
        Stage.ClearedChanged += (_, cleared) => ClearedChanged?.Invoke(this, cleared);
        Stage.Revealed += (why, heldMs) =>
        {
            LastRevealTick = Environment.TickCount64;
            LastRevealWhy = why;
            LastRevealHeldMs = heldMs;
            Revealed?.Invoke(why, heldMs);
        };
    }

    /// <summary>揭幕完成（换台出画计时用）：原因、幕布盖了多久。</summary>
    public event Action<string, long>? Revealed;

    /// <summary>最近一次揭幕的墙钟时刻/原因/幕布时长：换台收尾时判断「幕外页是不是已经出画了」。</summary>
    public long LastRevealTick { get; private set; }

    public string LastRevealWhy { get; private set; } = string.Empty;

    public long LastRevealHeldMs { get; private set; }

    /// <summary>这一页装的是哪条；x:Bind 靠这里的 PropertyChanged 重新取值。</summary>
    public VideoEntry Entry
    {
        get => _entry;
        private set
        {
            _entry = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Entry)));
        }
    }

    // 舞台不再自己挂右边距：那条带由宿主页的 SplitView（右侧 Inline Pane，OpenPaneLength=26）
    // 一次性挤出 Content。早前这里在 Entry 落定时仍跑 ApplyStageInset() 挂 34 的历史边距，
    // 与 Pane 叠成 26 + 34 = 60 的双重让位（用户看到的就是"改了 Pane 还是太宽"）。
    // XAML 与 code-behind 都不许再设 Stage.Margin，让位只算一次；详见 VideoPage.xaml 顶部注释。

    /// <summary>
    /// 左上角的状态文本：关注/朋友页把"没取到"这类真错灌进来；分享页留空。
    /// 推荐页的"抓流"诊断（Feed.Session 的并发/HTTP 状态/字节/条数）按用户 2026-11-23 的要求不再上屏。
    /// </summary>
    public string StatusText
    {
        get => _statusText;
        set
        {
            if (string.Equals(_statusText, value, StringComparison.Ordinal))
            {
                return;
            }

            _statusText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        }
    }

    /// <summary>全应用共享的设置视图模型：音量经它双向绑定并防抖落盘，页面不自建。</summary>
    public ViewModels.SettingsViewModel Settings { get; } = ((App)Application.Current).ViewModel;

    /// <summary>前台这条播到底了（连播开着时才有）：宿主拿它去取下一条。</summary>
    public event EventHandler? Ended;

    /// <summary>图文帖被手势层截下的那发滚轮（舞台不认翻图，只当换台）：参数是滚轮增量，宿主照自己那条滚轮路处理。</summary>
    public event EventHandler<int>? WheelRolled;

    /// <summary>键盘上下键要求换条：+1 = 下一条、-1 = 上一条。宿主照自己那条换台路走
    /// （与滚轮同一个节奏：攒格、冷却、方向、动效都在宿主手里，这里只报意图）。</summary>
    public event EventHandler<int>? SwitchRequested;

    /// <summary>在视频上按住并竖向拖动：舞台只报偏移，两页怎么跟手由宿主摆。</summary>
    public event EventHandler? DragStarted;
    public event EventHandler<Controls.MfStageControl.DragDeltaEventArgs>? DragDelta;
    public event EventHandler<Controls.MfStageControl.DragCompletedEventArgs>? DragCompleted;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>换台还没落地：宿主拿它挡滚轮。</summary>
    public bool IsSwitching => Stage.IsSwitching;

    /// <summary>诊断追踪的舞台 sink id（换台 trace 用，恒定值）。</summary>
    internal int TraceSinkId => Stage.TraceSinkId;

    /// <summary>评论面板是否展开（宿主处理滚轮落点用）。</summary>
    public bool IsCommentsPaneOpen => Stage.IsCommentsPaneOpen;

    /// <summary>手柄滚评论（像素，正＝往下翻）。回有没有真的滚起来，见 <see cref="Controls.MfStageControl.ScrollCommentsBy"/>。</summary>
    public bool ScrollCommentsBy(double pixels) => Stage.ScrollCommentsBy(pixels);

    /// <summary>评论面板开合变了：宿主把状态同步到另一页，两页保持同一个开合。</summary>
    public event EventHandler<bool>? CommentsPaneChanged;

    /// <summary>评论面板展开宽度。</summary>
    public double CommentsPaneWidth => Stage.CommentsPaneWidth;

    /// <summary>这一页是否处于清屏态（信息区与右侧竖排都收掉了）。宿主把刻度条摆在页面之外，
    /// 画面外不该留任何程序的东西，所以它拿这个值决定那一列收不收。</summary>
    public bool IsCleared => Stage.IsCleared;

    /// <summary>清屏状态变了：与 <see cref="IsCleared"/> 配对，让页面之外的宿主跟着收放。</summary>
    public event EventHandler<bool>? ClearedChanged;

    /// <summary>宿主给右缘刻度条递的账，原样转给舞台（宿主不直接碰 <c>MfStageControl</c>，
    /// 那一台在 Windows 档与 Uno 档是两份实现，公共面在这儿对齐）。
    /// 这两枚按视频 id 问本会话赞没赞、藏没藏。</summary>
    public static bool IsLikedInSession(string id) => Controls.MfStageControl.IsLikedInSession(id);

    public static bool IsCollectedInSession(string id) => Controls.MfStageControl.IsCollectedInSession(id);

    /// <summary>稍后再看列表读回来时登记到本会话账（从列表点开的视频按钮直接亮）。</summary>
    public static void MarkWatchLaterInSession(IEnumerable<string> ids) => Controls.MfStageControl.MarkWatchLaterInSession(ids);

    /// <summary>这一页正在放哪条的 id：宿主靠它避免把同一条重复装一次。</summary>
    public string ItemId => Stage.ItemId ?? string.Empty;

    /// <summary>本页手上有没有 mpv 会话。</summary>
    public bool HasBackend => Stage.HasBackend;

    /// <summary>本页是不是拆台态（停放/离场）。</summary>
    public bool IsTornDown => Stage.IsTornDown;

    /// <summary>本页会话当前装载的地址（没会话时为空串）。</summary>
    public string BackendUrl => Stage.BackendUrl;

    /// <summary>会话是否被小窗接管（槽位绝不能抽走它）。</summary>
    public bool IsPinnedToMini => Stage.IsPinnedToMini;

    /// <summary>
    /// 此刻台前那一页（全仓只有一处播放位）。系统热键不经过焦点与焦点树，只能从这里找播放对象：
    /// 宿主换台/离场时由 <see cref="Standby"/> 与 <see cref="Suspend"/> 维护，WeakReference 不拦回收。
    /// </summary>
    public static VideoPage? FrontPage =>
        _frontPage is { } weak && weak.TryGetTarget(out VideoPage? page) && page.IsLoaded ? page : null;

    private static WeakReference<VideoPage>? _frontPage;

    /// <summary>候场态：静音、起播即停（幕外那页用它预热下一条）。</summary>
    public bool Standby
    {
        get => Stage.Standby;
        set
        {
            bool was = Stage.Standby;
            Stage.Standby = value;

            if (value)
            {
                ClearFront(this);
            }
            else
            {
                _frontPage = new WeakReference<VideoPage>(this);
            }

            // 幕外那页停在场下，但它还在树上：Tab 不许落过去（看不见的焦点等于丢了键盘）。
            // 反过来，台上一页的舞台要能接焦点——点在画面上时那一发 Focus 靠它（见 MfStageControl.OnGesturePressed）。
            IsTabStop = !value;
            Stage.IsTabStop = !value;

            // 这一页刚上场（幕外 → 台上）：把键盘接过来。宿主换台只改两页的 Standby，
            // 焦点不会自己跟着走，不接这一手的话换完一条方向键就落到幕外那页手里了。
            // 正在打字的时候不抢：评论写到一半，连播换条不该把手从输入框里拽出来。
            if (was && !value && IsLoaded && !IsTextInputFocused())
            {
                Focus(FocusState.Programmatic);
            }
        }
    }

    /// <summary>
    /// 键盘：固定的四枚 + 设置页那张表里可改键的那些。
    ///
    /// 走 Preview 一路，不用 KeyDown：焦点停在按钮或右侧竖排上时，方向键会先被 XY 焦点导航
    /// 当成"挪焦点"吃掉，等它冒泡到这一层已经来不及。Preview 是从根往下走，本页先看一眼。
    /// 输入框例外——光标移动、输入法候选都要方向键，见到文字输入控件整段放手。
    ///
    /// 键位不写死在这一页：字母/数字那 16 条按设置里的改键账反查（<see cref="AppSettingsViewModel.ShortcutTagOf"/>），
    /// 用户改了键当场生效。上下翻页、快进快退、音量、暂停是官网钉死的四枚，这里直接认。
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // 幕外那页也在这条树上（两页乒乓都挂着同一手），它不说话；台上那页才认。
        if (Standby || IsTextInputFocused(e.OriginalSource as DependencyObject))
        {
            return;
        }

        // Ctrl/Alt/Win 按着的组合不算快捷键：Ctrl+C 不是「收藏」、Ctrl+V 不是「复制分享口令」
        bool command = ShortcutActions.HasCommandModifier();

        // ==== 官网钉死的四枚 ====
        switch (e.Key)
        {
            case VirtualKey.Up:
                e.Handled = true;
                SwitchRequested?.Invoke(this, -1);
                return;

            case VirtualKey.Down:
                e.Handled = true;
                SwitchRequested?.Invoke(this, 1);
                return;

            case VirtualKey.Left:
                e.Handled = true;
                Stage.SeekBy(-SeekStepSeconds);
                return;

            case VirtualKey.Right:
                e.Handled = true;
                Stage.SeekBy(SeekStepSeconds);
                return;

            case VirtualKey.Space:
                // 必须在 Preview 这一层吃掉：焦点若停在某枚按钮上，空格会被它当成"按下那枚按钮"
                if (!command)
                {
                    e.Handled = Stage.InvokeShortcut("pause");
                }

                return;

            // 音量调整：官网那行是「Shift + / Shift -」，主键区与数字小键盘两枚都认
            case OemPlusKey:
            case VirtualKey.Add:
                if (!command && IsShiftDown())
                {
                    e.Handled = true;
                    Stage.AdjustVolume(VolumeStep);
                }

                return;

            case OemMinusKey:
            case VirtualKey.Subtract:
                if (!command && IsShiftDown())
                {
                    e.Handled = true;
                    Stage.AdjustVolume(-VolumeStep);
                }

                return;
        }

        // ==== 可改键：屏上那一枚字母/数字反查动作（改键账优先）====
        // 这一档还没有对应能力的（关注 / 不感兴趣 / 相关推荐）回 false，键原样放走，不做成哑键。
        if (!command
            && ShortcutActions.KeyNameOf(e.Key) is { } name
            && Settings.AppSettingsVM.ShortcutTagOf(name) is { } tag)
        {
            e.Handled = Stage.InvokeShortcut(tag);
        }
    }

    /// <summary>Shift 按着没有：音量那两枚是官网写死的组合键，不按 Shift 时不抢 +/-。</summary>
    private static bool IsShiftDown() =>
        InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);

    /// <summary>
    /// 这一发键盘是不是在打字的地方（输入框/富文本框/密码框）：是的话整段非全局快捷键都放手。
    /// 先看事件原始来源，再看焦点元素：RichEditBox 有时把焦点落在模板内部/文本服务那侧，
    /// 只看 <see cref="FocusManager.GetFocusedElement()"/> 会漏；弹层又可能不在本页焦点树里，
    /// 原始来源这一路能把这类输入也挡住。
    /// </summary>
    private bool IsTextInputFocused(DependencyObject? originalSource = null)
    {
        if (IsInsideTextInput(originalSource))
        {
            return true;
        }

        object? focused = null;
        try
        {
            focused = XamlRoot is { } root
                ? FocusManager.GetFocusedElement(root)
                : FocusManager.GetFocusedElement();
        }
        catch (Exception)
        {
            // 页面还没挂进 XamlRoot 时这枚会拿不到；下面再走无参兜底。
        }

        if (IsInsideTextInput(focused as DependencyObject))
        {
            return true;
        }

        try
        {
            return IsInsideTextInput(FocusManager.GetFocusedElement() as DependencyObject);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsInsideTextInput(DependencyObject? node)
    {
        for (int depth = 0; node is not null && depth < 32; depth++)
        {
            if (node is TextBox or RichEditBox or PasswordBox or AutoSuggestBox or NumberBox)
            {
                return true;
            }

            DependencyObject? parent = null;
            try
            {
                parent = VisualTreeHelper.GetParent(node);
            }
            catch (Exception)
            {
                // 文本服务/内容元素不一定在可视树上；能拿到多少算多少。
            }

            if (ReferenceEquals(parent, node))
            {
                break;
            }

            node = parent;
        }

        return false;
    }

    /// <summary>
    /// <summary>
    /// Hand the host-maintained video context to the player. The player decides
    /// which neighboring entries need B2 recognition; the page does not start a
    /// second precompute worker here.
    /// </summary>
    public void SetPlaybackContext(IReadOnlyList<CropCandidate>? context)
    {
#if !HAS_UNO
        Stage.SetPlaybackContext(context);
#endif
    }

    /// <summary>把上下文里的官方清晰度表交给播放器做播放流预取；与黑边分析的 CropCandidate 分开。</summary>
    public void SetPlaybackCacheContext(IReadOnlyList<PlaybackCacheCandidate>? context)
    {
#if !HAS_UNO
        Stage.SetPlaybackCacheContext(context);
#endif
    }

        /// <summary>
        /// Build the standard-page context around the current item. The hosts pass
        /// their own relative ItemAt delegate and VideoEntry conversion; this keeps
        /// the context vocabulary in one place without inventing URLs.
        /// </summary>
        internal static IReadOnlyList<CropCandidate> BuildPlaybackContext(
            int radius,
            Func<int, VideoItem?> itemAt,
            Func<VideoItem, VideoEntry> toEntry)
        {
            List<CropCandidate> candidates = [];
            for (int offset = -radius; offset <= radius; offset++)
            {
                VideoItem? item = itemAt(offset);
                if (item is null)
                {
                    continue;
                }
                VideoEntry entry = toEntry(item);
                if (entry.Id.Length == 0 || entry.CropShadowUrl.Length == 0)
                {
                    continue;
                }
                candidates.Add(new CropCandidate(
                    entry.Id, entry.CropShadowUrl, entry.Width, entry.Height));
            }
            return candidates;
        }

        /// <summary>
        /// 播放缓存候选：只用官方档位表，不碰 CropCandidate.ShadowUrl。
        /// Direction: 0=当前 1=紧邻下一条 2=再下一条 3=反方向；距离用于同级排序。
        /// </summary>
        internal static IReadOnlyList<PlaybackCacheCandidate> BuildPlaybackCacheContext(
            int radius,
            Func<int, VideoItem?> itemAt,
            Func<VideoItem, VideoEntry> toEntry)
        {
            List<PlaybackCacheCandidate> candidates = [];
            for (int offset = -radius; offset <= radius; offset++)
            {
                VideoItem? item = itemAt(offset);
                if (item is null)
                {
                    continue;
                }
                VideoEntry entry = toEntry(item);
                if (entry.Id.Length == 0 || entry.Source.Length == 0 || entry.Qualities.Items.Count == 0)
                {
                    continue;
                }
                int direction = offset > 0 ? 1 : offset < 0 ? 3 : 0;
                candidates.Add(new PlaybackCacheCandidate(
                    entry.Id, entry.Qualities, entry.Source, direction, Math.Abs(offset)));
            }
            return candidates;
        }

    /// <summary>换成本条：舞台上会去装载新地址；起播与静音由 <see cref="Standby"/> 决定。
    /// 使用账本的计时在舞台里按播放状态累计，页面不再按“看了几条”记账。</summary>
    public void Bind(VideoEntry entry, string status = "")
    {
        StatusText = status;
        Entry = entry;
    }

    /// <summary>幕外那页的下一条评论预取：只取首页、只建行 VM，不占快照缓存预算（每个内存档位都做）。</summary>
    public void PrefetchComments(string id) => Stage.PrefetchComments(id);

    /// <summary>来源评论按 cid 置顶到评论列表（分享卡详情/@通知用）；条目 id 一起带上，等 ItemId 落位后不被换条清掉。</summary>
    public void SetPinnedComment(string commentId, string author, string text, string imageUrl, string authorSecUid = "") =>
        Stage.SetPinnedComment(Entry.Id, commentId, author, text, imageUrl, authorSecUid);

    public void ClearPinnedComment() => Stage.ClearPinnedComment();

    public void OpenCommentsPanel() => Stage.OpenCommentsPanel();

    public void CloseCommentsPanel() => Stage.CloseCommentsPanel();

    /// <summary>展开右侧面板并切到「合集」页（合集二级页进门时用； stage 里那本账按 MixId 自己认）。</summary>
    public void OpenMixPanel() => Stage.OpenMixPanel();

    /// <summary>宿主离场：松开播放源与订阅（锁屏式的幕外页不再偷偷装载）。</summary>
    public void Suspend()
    {
        ClearFront(this);
        Stage.Suspend();
    }

    /// <summary>宿主回场：重新架起播放链路，按当前 <see cref="Entry"/> 重装一次。</summary>
    public void Resume()
    {
        Stage.Resume();

        // 离场时把台前账摘了；回来若仍是台前那页就补回去（宿主两页都会 Resume，候场那页不登记）
        if (!Standby)
        {
            _frontPage = new WeakReference<VideoPage>(this);
        }
    }

    /// <summary>系统热键：播/停当前这条（与空格键同一条路，界面上的暂停图标跟着换）。</summary>
    public bool TogglePlayback() => Stage.InvokeShortcut("pause");

    /// <summary>
    /// 手柄：前后拨 <paramref name="seconds"/> 秒（与键盘左右键同一条落点），
    /// 回实际拨动了多少秒（带符号；0＝已经在头/尾上没动）。<paramref name="quiet"/> 为真时
    /// 不弹逐发提示——连拨的累计提示由调用方用 <see cref="ShowSeekToast"/> 报。
    /// </summary>
    public double SeekBy(double seconds, bool quiet = false) => Stage.SeekBy(seconds, quiet);

    /// <summary>手柄连拨进度时的累计提示：报这一整段总共拨了多少，不逐发报。</summary>
    public void ShowSeekToast(double accumulatedSeconds) => Stage.ShowSeekToast(accumulatedSeconds);


    /// <summary>手柄：音量档 ±<paramref name="delta"/>（与 Shift +/- 同一条路）。</summary>
    public void AdjustVolume(int delta) => Stage.AdjustVolume(delta);

    /// <summary>
    /// 手柄：按 <see cref="ShortcutActions"/> 的 Tag 走舞台同一入口（点赞/收藏/评论/全屏/弹幕…）。
    /// 认不出、或这一档还没有对应能力的动作回 false，与键盘那一手同一口径。
    /// </summary>
    public bool InvokeShortcut(string tag) => Stage.InvokeShortcut(tag);

    /// <summary>系统热键：上一条 / 下一条，交给宿主照它自己的换台路走（与方向键同一手）。</summary>
    public void RequestSwitch(int direction) => SwitchRequested?.Invoke(this, direction);

    private static void ClearFront(VideoPage page)
    {
        if (_frontPage is { } weak
            && weak.TryGetTarget(out VideoPage? front)
            && ReferenceEquals(front, page))
        {
            _frontPage = null;
        }
    }

    /// <summary>
    /// 点了作者头像（舞台回抛的）。这一页不是用 Frame 导航出来的、手里没有 Frame，
    /// 所以原样再往上一抛，让宿主（推荐页 / 分享视频页）用它们的 Frame 去开主页。
    /// </summary>
    public event EventHandler<Controls.MfStageControl.AuthorOpenEventArgs>? AuthorOpenRequested;

    private void OnAuthorOpen(object sender, Controls.MfStageControl.AuthorOpenEventArgs e) =>
        AuthorOpenRequested?.Invoke(this, e);

    /// <summary>
    /// 点了评论区里某个人的头像/昵称（评论面板回抛的）。同作者头像：本页手里没有 Frame，原样往上抛，
    /// 由宿主页用它们的 Frame 开主页——推荐/关注那两档对作者头像走的是「作者作品栏」，
    /// 评论里的人没有那一栏，所以另立一发，别混进 <see cref="AuthorOpenRequested"/>。
    /// </summary>
    public event EventHandler<Controls.MfStageControl.AuthorOpenEventArgs>? CommentUserOpenRequested;

    private void OnCommentUserOpen(object sender, Controls.MfStageControl.AuthorOpenEventArgs e) =>
        CommentUserOpenRequested?.Invoke(this, e);

    /// <summary>
    /// 点了音频入口块（舞台回抛的）。同作者头像：本页手里没有 Frame，原样上抛给宿主去开音乐页。
    /// </summary>
    public event EventHandler<Controls.MfStageControl.MusicOpenEventArgs>? MusicOpenRequested;

    private void OnMusicOpen(object sender, Controls.MfStageControl.MusicOpenEventArgs e) =>
        MusicOpenRequested?.Invoke(this, e);

    /// <summary>
    /// 右侧「合集」页点了某一集（舞台回抛的）。本页手里没有 Frame、也不持有播放列表账，
    /// 原样上抛给宿主——换条是宿主的事（推荐流插一条、合集页按集号跳）。
    /// </summary>
    public event EventHandler<Controls.MfStageControl.MixEpisodeEventArgs>? MixEpisodeSelected;

    private void OnMixEpisodeSelected(object sender, Controls.MfStageControl.MixEpisodeEventArgs e) =>
        MixEpisodeSelected?.Invoke(this, e);

}
