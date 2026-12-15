using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Controls;

/// <summary>
/// 播放列表刻度条上的一根杠：底槽 + 亮档（<see cref="LitLayer"/>，宿主拿它的 Opacity 演"哪一根是正在放的"）
/// + 两枚动作档（赞=红、藏=黄，整根压上）。本体不带状态与逻辑，只在 XAML 里摆那几层与色。
/// </summary>
public sealed partial class PlaylistMarkControl : UserControl
{
    public PlaylistMarkControl()
    {
        InitializeComponent();
    }

    /// <summary>亮档那一截：宿主拿它的 Opacity 演"哪一根是正在放的"。</summary>
    public UIElement LitLayer => Lit;

    /// <summary>
    /// 上动作档：广告（绿）最高优先；其次藏（黄）优先于赞（红）——既赞又藏走黄（11-01 拍板 5c），
    /// 都没就各枚一起收着、只留底槽。
    /// </summary>
    public void SetTint(bool liked, bool collected, bool ad = false)
    {
        Ad.Visibility = ad ? Visibility.Visible : Visibility.Collapsed;
        Collected.Visibility = !ad && collected ? Visibility.Visible : Visibility.Collapsed;
        Liked.Visibility = !ad && !collected && liked ? Visibility.Visible : Visibility.Collapsed;
    }
}
