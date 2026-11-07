
using WinDouYin.Contracts;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace WinDouYin.Views;

/// <summary>
/// 一条视频一整页的标准组件：舞台 + 信息区 + 右侧竖排 + 控制条都在 <see cref="Controls.MfStageControl"/> 里，
/// 页面只负责把一条 <see cref="VideoEntry"/> 接上去。推荐页和消息分享页共用这一套。
/// 这一页不是用 Frame 导航出来的，生命周期由宿主直接管（Bind / Standby / Suspend / Resume）。
/// </summary>
public sealed partial class VideoPage : Page, INotifyPropertyChanged
{
    /// <summary>键盘左右键一次拨多少秒（按住会连发，跟系统按键重复走）。</summary>
    private const double SeekStepSeconds = 5;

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
    }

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

    /// <summary>左上角的诊断状态文本（推荐页显示会话/序号，分享页留空）。</summary>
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

    /// <summary>评论面板是否展开（宿主处理滚轮落点用）。</summary>
    public bool IsCommentsPaneOpen => Stage.IsCommentsPaneOpen;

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

    /// <summary>这一页正在放哪条的 id：宿主靠它避免把同一条重复装一次。</summary>
    public string ItemId => Stage.ItemId ?? string.Empty;

    /// <summary>候场态：静音、起播即停（幕外那页用它预热下一条）。</summary>
    public bool Standby
    {
        get => Stage.Standby;
        set
        {
            bool was = Stage.Standby;
            Stage.Standby = value;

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
    /// 方向键：上下换条、左右拨进度（一次 <see cref="SeekStepSeconds"/> 秒）。
    ///
    /// 走 Preview 一路，不用 KeyDown：焦点停在按钮或右侧竖排上时，方向键会先被 XY 焦点导航
    /// 当成"挪焦点"吃掉，等它冒泡到这一层已经来不及。Preview 是从根往下走，本页先看一眼。
    /// 输入框例外——光标移动、输入法候选都要方向键，见到文字输入控件整段放手。
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // 幕外那页也在这条树上（两页乒乓都挂着同一手），它不说话；台上那页才认。
        if (Standby || IsTextInputFocused())
        {
            return;
        }

        switch (e.Key)
        {
            case Windows.System.VirtualKey.Up:
                e.Handled = true;
                SwitchRequested?.Invoke(this, -1);
                break;

            case Windows.System.VirtualKey.Down:
                e.Handled = true;
                SwitchRequested?.Invoke(this, 1);
                break;

            case Windows.System.VirtualKey.Left:
                e.Handled = true;
                Stage.SeekBy(-SeekStepSeconds);
                break;

            case Windows.System.VirtualKey.Right:
                e.Handled = true;
                Stage.SeekBy(SeekStepSeconds);
                break;
        }
    }

    /// <summary>焦点是不是落在打字的地方（输入框/富文本框）：是的话方向键归光标，这一页不抢。</summary>
    private static bool IsTextInputFocused()
    {
        // 无参这枚在 WinUI 投影里回的是 object（Uno 投影同样是 object），先收成 DependencyObject 再往上走。
        DependencyObject? node = FocusManager.GetFocusedElement() as DependencyObject;
        for (int depth = 0; node is not null && depth < 32; depth++)
        {
            if (node is TextBox or RichEditBox)
            {
                return true;
            }

            node = VisualTreeHelper.GetParent(node);
        }

        return false;
    }

    /// <summary>换成本条：舞台上会去装载新地址；起播与静音由 <see cref="Standby"/> 决定。
    /// 使用账本的计时在舞台里按播放状态累计，页面不再按“看了几条”记账。</summary>
    public void Bind(VideoEntry entry, string status = "")
    {
        StatusText = status;
        Entry = entry;
    }

    /// <summary>来源评论按 cid 置顶到评论列表（分享卡详情用）。</summary>
    public void SetPinnedComment(string commentId, string author, string text, string imageUrl, string authorSecUid = "") =>
        Stage.SetPinnedComment(commentId, author, text, imageUrl, authorSecUid);

    public void ClearPinnedComment() => Stage.ClearPinnedComment();

    public void OpenCommentsPanel() => Stage.OpenCommentsPanel();

    public void CloseCommentsPanel() => Stage.CloseCommentsPanel();

    /// <summary>宿主离场：松开播放源与订阅（锁屏式的幕外页不再偷偷装载）。</summary>
    public void Suspend() => Stage.Suspend();

    /// <summary>宿主回场：重新架起播放链路，按当前 <see cref="Entry"/> 重装一次。</summary>
    public void Resume() => Stage.Resume();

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
}
