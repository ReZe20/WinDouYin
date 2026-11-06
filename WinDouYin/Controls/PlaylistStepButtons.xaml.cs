using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Controls;

/// <summary>
/// 「上下按钮」那一档的右侧小控件：两枚按钮只报方向，换台仍由宿主页那条现成的滚轮/键盘路径做
/// （四页各自把 <see cref="DirectionRequested"/> 接到 <c>OnPlaylistStepRequested</c>）。
/// 摆位归宿主页：它站在 <c>PlaylistSplit</c> 的右侧 Inline Pane 里，与刻度条同一条 26 宽带。
/// </summary>
public sealed partial class PlaylistStepButtons : UserControl
{
    /// <summary>点了一枚：<c>-1</c> = 上一条，<c>+1</c> = 下一条。</summary>
    public event EventHandler<int>? DirectionRequested;

    private bool _chromeHidden;

    public PlaylistStepButtons()
    {
        InitializeComponent();

        // 不写 x:Uid 的附加属性：附加属性那条 MRT 路径在 Uno 档不保证解析得了，
        // 这里跟 StageBackdrop.DisplayName 一样按当前显示语言现取，Tooltip 与无障碍名一并给。
        string up = Strings.Get("PlaylistStepUp/Text");
        string down = Strings.Get("PlaylistStepDown/Text");
        AutomationProperties.SetName(UpButton, up);
        AutomationProperties.SetName(DownButton, down);
        ToolTipService.SetToolTip(UpButton, up);
        ToolTipService.SetToolTip(DownButton, down);
    }

    /// <summary>舞台清屏那一档：画面外不该留任何程序的东西，这两枚跟着刻度条一起收。</summary>
    public bool ChromeHidden
    {
        get => _chromeHidden;
        set
        {
            _chromeHidden = value;
            Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void OnUpClick(object sender, RoutedEventArgs e) => DirectionRequested?.Invoke(this, -1);

    private void OnDownClick(object sender, RoutedEventArgs e) => DirectionRequested?.Invoke(this, 1);
}
