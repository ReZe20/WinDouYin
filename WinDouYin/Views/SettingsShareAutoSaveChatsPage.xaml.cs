using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using WinDouYin.Contracts;
using WinDouYin.Service;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 设置 → 消息 → 分享自动保存的聊天选择页：列出当前已知聊天，勾选结果直接维护对应方向的清单。
/// 本页与聊天「更多」面板共用 AppSettingsVM 的两份会话清单，任意一边改动都会同步到另一边。
/// </summary>
public sealed partial class SettingsShareAutoSaveChatsPage : Page
{
    private enum ChatSortMode
    {
        Default,
        Recent,
        Name,
    }

    public SettingsViewModel ViewModel { get; }

    public ObservableCollection<ShareAutoSaveChatChoice> Chats { get; } = [];

    private readonly List<ShareAutoSaveChatChoice> _allChoices = [];
    private ShareAutoSaveDirection _direction = ShareAutoSaveDirection.Incoming;
    private ChatSortMode _sortMode = ChatSortMode.Default;
    private string _searchText = string.Empty;
    private int _loadVersion;

    public SettingsShareAutoSaveChatsPage()
    {
        var app = Application.Current as App;
        ViewModel = app?.ViewModel ?? new SettingsViewModel(new ConfigService());
        InitializeComponent();
        DataContext = this;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        _direction = e.Parameter is ShareAutoSaveDirection direction
            ? direction
            : ShareAutoSaveDirection.Incoming;
        _searchText = string.Empty;
        _sortMode = ChatSortMode.Default;
        ChatSearchBox.Text = string.Empty;
        SortDefaultItem.IsChecked = true;
        SortRecentItem.IsChecked = false;
        SortNameItem.IsChecked = false;
        TitleText.Text = Strings.Get(_direction == ShareAutoSaveDirection.Incoming
            ? "Settings_ShareAutoSaveIncomingChatsTitle/Text"
            : "Settings_ShareAutoSaveOutgoingChatsTitle/Text");
        DescriptionText.Text = Strings.Get(_direction == ShareAutoSaveDirection.Incoming
            ? "Settings_ShareAutoSaveIncomingChatsDescription/Text"
            : "Settings_ShareAutoSaveOutgoingChatsDescription/Text");

        ClearChoices();
        UpdateCount();

        ViewModel.AppSettingsVM.PropertyChanged -= OnShareAutoSaveSettingsChanged;
        ViewModel.AppSettingsVM.PropertyChanged += OnShareAutoSaveSettingsChanged;
        WireProfilesEvent();
        Douyin.FeedChanged -= OnBackendFeedChanged;
        Douyin.FeedChanged += OnBackendFeedChanged;
        StartLoadChoices(showLoading: true);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _loadVersion++;
        ViewModel.AppSettingsVM.PropertyChanged -= OnShareAutoSaveSettingsChanged;
        Douyin.FeedChanged -= OnBackendFeedChanged;
        UnwireProfilesEvent();
        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;
        base.OnNavigatedFrom(e);
    }

    /// <summary>ImProfilesRefreshed 挂在哪枚门面上（热切换时摘旧挂新，别拿新门面去减旧订阅）。</summary>
    private IDouyinFeed? _profilesFeed;

    private void WireProfilesEvent()
    {
        if (!Douyin.Attached)
        {
            return;
        }

        IDouyinFeed feed = Douyin.Feed;
        if (ReferenceEquals(_profilesFeed, feed))
        {
            return;
        }

        if (_profilesFeed is not null)
        {
            _profilesFeed.ImProfilesRefreshed -= OnImProfilesRefreshed;
        }

        _profilesFeed = feed;
        feed.ImProfilesRefreshed += OnImProfilesRefreshed;
    }

    private void UnwireProfilesEvent()
    {
        if (_profilesFeed is null)
        {
            return;
        }

        _profilesFeed.ImProfilesRefreshed -= OnImProfilesRefreshed;
        _profilesFeed = null;
    }

    /// <summary>宿主热切换取数后端：页面开着时把会话资料事件改挂到新门面上。</summary>
    private void OnBackendFeedChanged() => DispatcherQueue.TryEnqueue(WireProfilesEvent);

    private void StartLoadChoices(bool showLoading)
    {
        int version = ++_loadVersion;
        if (showLoading)
        {
            LoadingRing.IsActive = true;
            LoadingRing.Visibility = Visibility.Visible;
            UpdateEmptyState();
        }

        _ = LoadChoicesAsync(version, _direction);
    }

    private async Task LoadChoicesAsync(int version, ShareAutoSaveDirection direction)
    {
        IReadOnlyList<ImConversation> cached;
        try
        {
            cached = await Task.Run(ImConversationStore.Load);
        }
        catch (Exception ex)
        {
            cached = [];
            App.Log("MSG 自动保存聊天资料读取失败 · " + ex.Message);
        }

        if (version != _loadVersion || direction != _direction)
        {
            return;
        }

        var identities = new Dictionary<string, ImConversation>(cached.Count, StringComparer.Ordinal);
        foreach (ImConversation conversation in cached)
        {
            if (!string.IsNullOrWhiteSpace(conversation.Id))
            {
                identities[conversation.Id] = conversation;
            }
        }

        ApplyChoices(direction, identities);
    }

    private void ApplyChoices(
        ShareAutoSaveDirection direction,
        IReadOnlyDictionary<string, ImConversation>? identities)
    {
        ClearChoices();
        foreach (ShareAutoSaveChatChoice choice in ViewModel.BuildShareAutoSaveChatChoices(direction, identities))
        {
            choice.PropertyChanged += OnChoicePropertyChanged;
            _allChoices.Add(choice);
        }

        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;
        ApplyView();
        UpdateCount();
    }

    private void ClearChoices()
    {
        foreach (ShareAutoSaveChatChoice choice in _allChoices)
        {
            choice.PropertyChanged -= OnChoicePropertyChanged;
        }
        _allChoices.Clear();
        Chats.Clear();
    }

    private void ApplyView()
    {
        IEnumerable<ShareAutoSaveChatChoice> visible = _allChoices;
        string query = _searchText.Trim();
        if (query.Length > 0)
        {
            visible = visible.Where(choice =>
                choice.SearchText.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        if (_sortMode == ChatSortMode.Recent)
        {
            visible = visible.OrderByDescending(static choice => choice.LastTimeMs);
        }
        else if (_sortMode == ChatSortMode.Name)
        {
            visible = visible.OrderBy(
                static choice => choice.Title,
                StringComparer.CurrentCultureIgnoreCase);
        }

        Chats.Clear();
        int index = 0;
        foreach (ShareAutoSaveChatChoice choice in visible)
        {
            choice.SetAlternate(index % 2 == 1);
            Chats.Add(choice);
            index++;
        }
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        bool loading = LoadingRing.Visibility == Visibility.Visible;
        EmptyText.Visibility = !loading && _allChoices.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        NoMatchText.Visibility = !loading && _allChoices.Count > 0 && Chats.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnImProfilesRefreshed(object? sender, EventArgs e)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            if (IsLoaded)
            {
                StartLoadChoices(showLoading: false);
            }
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsLoaded)
            {
                StartLoadChoices(showLoading: false);
            }
        });
    }

    private void OnChoicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShareAutoSaveChatChoice.IsSelected))
        {
            UpdateCount();
        }
    }

    private void OnShareAutoSaveSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        string collectionName = _direction == ShareAutoSaveDirection.Incoming
            ? nameof(AppSettingsViewModel.ShareAutoSaveIncomingChats)
            : nameof(AppSettingsViewModel.ShareAutoSaveOutgoingChats);
        if (e.PropertyName != collectionName)
        {
            return;
        }

        foreach (ShareAutoSaveChatChoice choice in _allChoices)
        {
            bool selected = _direction == ShareAutoSaveDirection.Incoming
                ? ViewModel.AppSettingsVM.IsShareAutoSaveIncomingEnabled(choice.ConversationId)
                : ViewModel.AppSettingsVM.IsShareAutoSaveOutgoingEnabled(choice.ConversationId);
            choice.SetSelectedFromSettings(selected);
        }
    }

    private void UpdateCount() =>
        CountText.Text = string.Format(
            Strings.Get("Settings_ShareAutoSaveChatCount_Format"),
            _allChoices.Count(static choice => choice.IsSelected));

    private void OnChatSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        string text = sender.Text ?? string.Empty;
        if (string.Equals(_searchText, text, StringComparison.Ordinal))
        {
            return;
        }

        _searchText = text;
        ApplyView();
    }

    private void OnSortModeClick(object sender, RoutedEventArgs e)
    {
        ChatSortMode mode = sender is FrameworkElement { Tag: string tag }
            ? tag switch
            {
                "Recent" => ChatSortMode.Recent,
                "Name" => ChatSortMode.Name,
                _ => ChatSortMode.Default,
            }
            : ChatSortMode.Default;
        if (_sortMode == mode)
        {
            return;
        }

        _sortMode = mode;
        ApplyView();
    }

    private void ThemeRefresh_Opened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (Frame?.CanGoBack == true)
        {
            Frame.GoBack();
        }
    }
}
