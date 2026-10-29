using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using WinDouYin.Service;

namespace WinDouYin.Views;

/// <summary>
/// 接入记录的三级页：这一条接入能做哪几项能力。
/// 导航参数是列表那一行本身（<see cref="McpAccessRow"/>），所以这里勾完，回列表那一格的字立刻跟着变；
/// 每一次勾选当场写盘，MCP 那边下一次调用就按新值走，不用重连。
/// </summary>
public sealed partial class SettingsMcpAccessPage : Page
{
    public ObservableCollection<McpPermissionOption> Groups { get; } = [];

    private McpAccessRow? _row;

    /// <summary>绑定源铺好之前不许写盘：ItemsSource 重设那一拍控件也可能报一次 Click。</summary>
    private bool _ready;

    public SettingsMcpAccessPage()
    {
        InitializeComponent();
        DataContext = this;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        _ready = false;
        _row = e.Parameter as McpAccessRow;
        Groups.Clear();

        if (_row is null)
        {
            // 列表那一行已经不在了（在别的窗口里被移除）：这页只剩一句实话，不给一个能点的空表。
            ClientLine.Text = Strings.Get("Settings_McpCapGone");
            SavedLine.Text = string.Empty;
            AccountLine.Text = string.Empty;
            return;
        }

        // 每回进这页都从盘上重读：这一行可能在别处刚被改过（另一个 agent 上报，或设置页另一头刷新）。
        McpAccessEntry? entry = McpAccessStore.Load()
            .FirstOrDefault(r => string.Equals(r.Key, _row.Key, StringComparison.Ordinal));

        IReadOnlyList<string> granted = entry?.Capabilities ?? [];
        foreach (McpPermissionOption group in McpPermissions.Template(granted))
        {
            Groups.Add(group);
        }

        _row.ApplyCapabilities(granted);

        ClientLine.Text = _row.Title;
        AccountLine.Text = _row.AccountName.Length == 0
            ? Strings.Get("Settings_McpCapAccountNone")
            : $"{_row.AccountName}（{Strings.Get("Settings_McpCapAccountNote")}）";
        SavedLine.Text = Summary();
        _ready = true;
    }

    private void Group_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || _row is null
            || sender is not CheckBox { IsChecked: var state, Tag: McpPermissionOption option })
        {
            return;
        }

        // 勾选框自己那一格是真值（三态没开，null 当没勾）：VM 跟着对齐，不跟绑定赌先后。
        option.IsChecked = state == true;
        Save();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (McpPermissionOption group in Groups)
        {
            group.IsChecked = true;
        }

        Save();
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (McpPermissionOption group in Groups)
        {
            group.IsChecked = false;
        }

        Save();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => Frame?.GoBack();

    private void Save()
    {
        if (_row is null)
        {
            return;
        }

        IReadOnlyList<string> granted = McpPermissions.Granted(Groups);
        McpAccessStore.SetCapabilities(_row.Key, granted);

        // 列表那一行拿同一份值重算它的格子文字（同一枚对象，返回去不用刷新）。
        _row.ApplyCapabilities(granted);
        SavedLine.Text = Summary();
    }

    private string Summary()
    {
        int count = Groups.Count(static g => g.IsChecked);
        int total = Groups.Count;

        if (total == 0)
        {
            return string.Empty;
        }

        return count switch
        {
            0 => Strings.Get("Settings_McpCapNoneTip"),
            _ when count == total => string.Format(Strings.Get("Settings_McpCapAllTip"), total),
            _ => string.Format(Strings.Get("Settings_McpCapSaved"), count, total),
        };
    }
}
