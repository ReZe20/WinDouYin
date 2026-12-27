using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using WinDouYin.Contracts;
using WinDouYin.Models;

namespace WinDouYin.Controls;

/// <summary>
/// 标题栏左上角的取数后端选择处（在程序图标右侧）：只显示插件名（空实现显示「空实现」），不显示插件图标。
/// 点它弹原生 <see cref="MenuFlyout"/>：行是 <see cref="RadioMenuFlyoutItem"/>（原生单选态标当前项，
/// 不往文字里加勾），带插件图标（Segoe Fluent Icons：插件=Puzzle，空实现=Blocked），不显示文件目录。
/// 点一项 <see cref="DouyinBoot.SwitchBackendAsync"/> 运行期热切换；状态随 <see cref="Douyin.FeedChanged"/> 刷新。
/// 做成独立控件而不是写在 Window 里（Window 内 x:Bind 生成类有 FrameworkElement 根的限制，参照 AccountBadge）。
///
/// 注意：本控件在 <c>MainWindow.SetRegionsForCustomTitleBar</c> 的 passthrough 账里（点击才到得了 XAML），
/// 所以它这一块**不能按住拖窗**（跟搜索框、账号头像一样；顶栏里只有程序图标/空白处归系统当拖动区）。
/// 以前左上角那枚透明 Button 只是键盘焦点占位，故意不进 passthrough，鼠标按下走系统标题栏拖动。
/// </summary>
public sealed partial class BackendChip : UserControl, INotifyPropertyChanged
{
    private bool _switching;
    private string? _lastSwitchError;

    public BackendChip()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Douyin.FeedChanged -= OnFeedChanged;
            Douyin.FeedChanged += OnFeedChanged;
            UpdateState();
        };
        Unloaded += (_, _) => Douyin.FeedChanged -= OnFeedChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private string _label = "";
    public string Label
    {
        get => _label;
        private set
        {
            if (_label == value)
            {
                return;
            }

            _label = value;
            Notify(nameof(Label));
        }
    }

    private string _tooltipText = "";
    public string TooltipText
    {
        get => _tooltipText;
        private set
        {
            if (_tooltipText == value)
            {
                return;
            }

            _tooltipText = value;
            Notify(nameof(TooltipText));
        }
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void OnFeedChanged()
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            UpdateState();
            return;
        }

        DispatcherQueue.TryEnqueue(UpdateState);
    }

    private void UpdateState()
    {
        BackendPluginStatus? status = DouyinBoot.Status;
        if (status is { FromPlugin: true })
        {
            string name = status.PluginName;
            if (string.IsNullOrWhiteSpace(name))
            {
                name = status.PluginId;
            }

            Label = string.IsNullOrWhiteSpace(name) ? Strings.Get("TitleBar_BackendPlugin") : name;
        }
        else
        {
            Label = Strings.Get("TitleBar_BackendStub");
        }

        if (_lastSwitchError is not null)
        {
            TooltipText = _lastSwitchError;
        }
        else if (status is { FromPlugin: true } plugin)
        {
            string version = string.IsNullOrWhiteSpace(plugin.PluginVersion) ? "" : " v" + plugin.PluginVersion;
            TooltipText = $"取数后端：{Label}{version} · 点击切换";
        }
        else
        {
            TooltipText = "取数后端：空实现（未安装插件）· 点击切换";
        }
    }

    private void OnChipClick(object sender, RoutedEventArgs e)
    {
        if (FlyoutBase.GetAttachedFlyout(ChipButton) is not MenuFlyout menu)
        {
            return;
        }

        BuildMenu(menu);
        FlyoutBase.ShowAttachedFlyout(ChipButton);
    }

    private void BuildMenu(MenuFlyout menu)
    {
        _lastSwitchError = null;
        string activeId = DouyinBoot.Status is { FromPlugin: true } st ? st.PluginId : DouyinBoot.StubId;

        menu.Items.Clear();
        foreach (BackendPluginChoice choice in BackendPluginChoice.BuildChoices())
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = choice.Label,
                GroupName = "WinDouYin.Backend",
                IsChecked = string.Equals(choice.Id, activeId, StringComparison.OrdinalIgnoreCase),
                // 图标用 Segoe Fluent Icons 的字形（插件=Puzzle EA86，空实现=Blocked E733）。
                // 不在代码里搬 PathIcon 的 Geometry：几何对象已挂在隐藏图标上，再赋给第二枚 PathIcon 会抛 0x80070057。
                Icon = new FontIcon { Glyph = choice.IsStub ? "\uE733" : "\uEA86", FontSize = 16 },
                Tag = choice.Id,
            };
            item.Click += OnMenuItemClick;
            menu.Items.Add(item);
        }

        UpdateState();
    }

    private async void OnMenuItemClick(object sender, RoutedEventArgs e)
    {
        if (_switching || sender is not FrameworkElement { Tag: string id } || string.IsNullOrEmpty(id))
        {
            return;
        }

        await SwitchToAsync(id);
    }

    private async Task SwitchToAsync(string id)
    {
        _switching = true;
        _lastSwitchError = null;
        try
        {
            BackendPluginStatus status = await DouyinBoot.SwitchBackendAsync(id);
            App.Log("顶栏：热切换取数后端 · " + status.Note);
        }
        catch (Exception ex)
        {
            _lastSwitchError = "切换失败：" + ex.Message;
            App.Log("顶栏：热切换取数后端失败 · " + ex.Message);
        }
        finally
        {
            _switching = false;
        }

        UpdateState();
    }
}
