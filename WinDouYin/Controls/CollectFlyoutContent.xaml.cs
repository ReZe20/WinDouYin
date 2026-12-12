using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.Contracts;
using WinDouYin.ViewModels;

namespace WinDouYin.Controls;

/// <summary>
/// 收藏夹悬浮面板的内容：只负责勾选状态与三态（载入/列表/错误），不碰网络。
/// 写入时机由宿主（<see cref="MfStageControl"/>）在 flyout 关闭后统一防抖处理。
/// </summary>
public sealed partial class CollectFlyoutContent : UserControl, INotifyPropertyChanged
{
    private readonly ObservableCollection<CollectFolderRow> _rows = [];

    public CollectFlyoutContent()
    {
        InitializeComponent();
        FoldersList.ItemsSource = _rows;
        SetLoading();
        RefreshSelectedCount();
    }

    /// <summary>勾选/取消勾选（宿主据此更新待写入集合）。</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>错误态点了"重试"。</summary>
    public event EventHandler? RetryRequested;

    public event PropertyChangedEventHandler? PropertyChanged;

    private int _selectedCount;

    /// <summary>标题区的实时选择数；只在勾选/换夹/重置时推一次通知，XAML 只管 x:Bind。</summary>
    public int SelectedCount
    {
        get => _selectedCount;
        private set
        {
            if (_selectedCount == value)
            {
                return;
            }

            _selectedCount = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedCount)));
        }
    }

    private void RefreshSelectedCount() => SelectedCount = _rows.Count(static r => r.IsChecked == true);

    // ===== 新建收藏夹 =====
    private bool _isCreating;
    private string _newName = string.Empty;
    private bool _isPrivate;

    /// <summary>标题区 + 号点开的新建输入行是否展开。</summary>
    public bool IsCreating
    {
        get => _isCreating;
        private set
        {
            if (_isCreating == value) return;
            _isCreating = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCreating)));
            // 逐帧高度动画：Flyout 内容变高 → presenter 跟着重排 → 上边缘平滑抬高。
            if (value) CreateHost.Expand(); else CreateHost.Collapse();
        }
    }

    /// <summary>新收藏夹名字（TextBox TwoWay）。</summary>
    public string NewName
    {
        get => _newName;
        set
        {
            if (string.Equals(_newName, value, StringComparison.Ordinal)) return;
            _newName = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NewName)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanCreate)));
        }
    }

    /// <summary>私密开关：true=非公开（secret=1），false=公开（secret=0）。</summary>
    public bool IsPrivate
    {
        get => _isPrivate;
        set
        {
            if (_isPrivate == value) return;
            _isPrivate = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPrivate)));
        }
    }

    public bool CanCreate => NewName.Trim().Length > 0;

    /// <summary>点创建：宿主据此写接口并刷新列表（参数：名字, 是否私密）。</summary>
    public event EventHandler<(string Name, bool Secret)>? CreateRequested;

    private void OnAddFolderClick(object sender, RoutedEventArgs e)
    {
        IsCreating = !IsCreating;
        if (IsCreating)
        {
            NewName = string.Empty;
            IsPrivate = false;
            NewNameBox.Focus(FocusState.Programmatic);
        }
    }

    private void OnCreateFolderClick(object sender, RoutedEventArgs e)
    {
        string name = NewName.Trim();
        if (name.Length == 0) return;
        CreateRequested?.Invoke(this, (name, IsPrivate));
        IsCreating = false;
    }

    /// <summary>每次打开面板时把新建行也收起。</summary>
    public void ResetCreatePanel()
    {
        IsCreating = false;
        NewName = string.Empty;
        IsPrivate = false;
    }

    /// <summary>
    /// 新建成功后本地插一行（保留现有勾选，不 Clear 重建、不发请求）。已存在则不动。
    /// 新夹按官方列表顺序追加在末尾。
    /// </summary>
    public void AppendFolder(CollectFolder folder)
    {
        if (_rows.Any(r => string.Equals(r.Id, folder.Id, StringComparison.Ordinal)))
        {
            return;
        }

        _rows.Insert(0, new CollectFolderRow(folder));
        EmptyPanel.Visibility = Visibility.Collapsed;
        StatusText.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        ListHost.Visibility = Visibility.Visible;
    }

    public IReadOnlyList<CollectFolder> SelectedFolders =>
        _rows.Where(static r => r.IsChecked == true)
            .Select(static r => new CollectFolder(r.Id, r.Name, r.Count))
            .ToList();

    public void SetLoading()
    {
        ListHost.Visibility = Visibility.Collapsed;
        EmptyPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        StatusText.Visibility = Visibility.Visible;
    }

    public void SetFolders(IReadOnlyList<CollectFolder> folders)
    {
        _rows.Clear();
        foreach (CollectFolder folder in folders)
        {
            _rows.Add(new CollectFolderRow(folder));
        }

        StatusText.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        EmptyPanel.Visibility = folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ListHost.Visibility = folders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshSelectedCount();
    }

    public void SetError(string message)
    {
        ListHost.Visibility = Visibility.Collapsed;
        EmptyPanel.Visibility = Visibility.Collapsed;
        StatusText.Visibility = Visibility.Collapsed;
        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
    }

    /// <summary>每次打开面板时清空上一回的勾选。</summary>
    public void ResetSelection()
    {
        foreach (CollectFolderRow row in _rows)
        {
            row.IsChecked = false;
        }

        RefreshSelectedCount();
        ResetCreatePanel();
    }

    private void OnFolderChecked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CollectFolderRow row)
        {
            row.IsChecked = true;
        }

        RefreshSelectedCount();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnFolderUnchecked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CollectFolderRow row)
        {
            row.IsChecked = false;
        }

        RefreshSelectedCount();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnRetryClick(object sender, RoutedEventArgs e) => RetryRequested?.Invoke(this, EventArgs.Empty);
}
