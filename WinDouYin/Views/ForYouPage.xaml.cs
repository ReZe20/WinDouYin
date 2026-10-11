using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace WinDouYin.Views;

public sealed partial class ForYouPage : Page
{
    private const int WheelNotch = 120;

    private int _wheelAccumulator;

    public ForYouViewModel ViewModel { get; } = new();

    public ForYouPage()
    {
        InitializeComponent();
    }

    /// <summary>
    /// WinUI 3 没有 UWP 的 PointerWheelEventArgs，delta 要从 GetCurrentPoint 拿到的
    /// Microsoft.UI.Input.PointerPoint.Properties.MouseWheelDelta 读。
    /// 平滑滚轮一次惯性会连发几十个事件，攒满一格才换一条，否则会瞬间跳过十几条。
    /// </summary>
    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        base.OnPointerWheelChanged(e);

        _wheelAccumulator += e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (Math.Abs(_wheelAccumulator) < WheelNotch)
        {
            return;
        }

        if (_wheelAccumulator > 0)
        {
            Stage.SwitchDirection = -1;
            ViewModel.MovePrevious();
        }
        else
        {
            Stage.SwitchDirection = 1;
            _ = ViewModel.MoveNextAsync();
        }

        _wheelAccumulator = 0;
        e.Handled = true;
    }
}
