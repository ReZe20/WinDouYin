using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Views;

/// <summary>
/// 一条视频的页面参数：条目本身跟着页面走，列表和状态留在共享的 <see cref="ForYouViewModel"/> 里。
/// </summary>
public sealed record VideoPageArgs(ForYouViewModel ViewModel, VideoItem Item);

/// <summary>
/// 一条视频一整页。宿主（<see cref="ForYouPage"/>）常驻两页轮流上场：场上一页在放，
/// 幕外一页候场预热下一条——换台就是把两页对滑，不用等网络。
/// 所以这一页**不是**用 Frame 导航出来的，生命周期由宿主直接管（Bind / Standby）。
/// </summary>
public sealed partial class VideoPage : Page, INotifyPropertyChanged
{
    private VideoPageArgs? _args;

    public VideoPage()
    {
        InitializeComponent();
        Stage.Ended += (_, _) => Ended?.Invoke(this, EventArgs.Empty);
        Stage.WheelRolled += (_, delta) => WheelRolled?.Invoke(this, delta);
    }

    /// <summary>这一页装的是哪条；x:Bind 靠这里的 PropertyChanged 重新取值。</summary>
    public VideoPageArgs? Args
    {
        get => _args;
        private set
        {
            _args = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Args)));
        }
    }

    /// <summary>全应用共享的设置视图模型：音量经它双向绑定并防抖落盘，页面不自建。</summary>
    public ViewModels.SettingsViewModel Settings { get; } = ((App)Application.Current).ViewModel;

    /// <summary>前台这条播到底了（连播开着时才有）：宿主拿它去取下一条。</summary>
    public event EventHandler? Ended;

    /// <summary>图文层吃下的那发滚轮（舞台不认翻图，只当换台）：参数是滚轮增量，宿主照自己那条滚轮路处理。</summary>
    public event EventHandler<int>? WheelRolled;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>换台还没落地：宿主拿它挡滚轮。</summary>
    public bool IsSwitching => Stage.IsSwitching;

    /// <summary>这一页正在放哪条：宿主靠它避免把同一条重复装一次。</summary>
    public VideoItem? Item => _args?.Item;

    /// <summary>候场态：静音、起播即停（幕外那页用它预热下一条）。</summary>
    public bool Standby
    {
        get => Stage.Standby;
        set => Stage.Standby = value;
    }

    /// <summary>换成本条：舞台上会去装载新地址；起播与静音由 <see cref="Standby"/> 决定。</summary>
    public void Bind(VideoPageArgs args) => Args = args;
}
