using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinDouYin.Contracts;
using WinDouYin.Models;

namespace WinDouYin.ViewModels;

public enum ShareAutoSaveDirection
{
    Incoming,
    Outgoing,
}

/// <summary>设置 → 消息 → 分享自动保存的聊天选择页里一行。</summary>
public sealed partial class ShareAutoSaveChatChoice : ObservableObject
{
    private readonly Action<ShareAutoSaveChatChoice, bool> _selectionChanged;
    private readonly string _avatarUrl;
    private bool _avatarStarted;
    private ImageSource? _avatar;
    private bool _isAlternate;
    private bool _isSelected;

    public ShareAutoSaveChatChoice(
        string conversationId,
        string title,
        int type,
        string kindText,
        string initials,
        string avatarUrl,
        long lastTimeMs,
        string searchText,
        bool isSelected,
        Action<ShareAutoSaveChatChoice, bool> selectionChanged)
    {
        ConversationId = conversationId;
        Title = title;
        Type = type;
        KindText = kindText;
        Initials = initials;
        _avatarUrl = avatarUrl;
        LastTimeMs = lastTimeMs;
        SearchText = searchText;
        _isSelected = isSelected;
        _selectionChanged = selectionChanged;
    }

    public string ConversationId { get; }

    public string Title { get; }

    public int Type { get; }

    public string KindText { get; }

    public string Initials { get; }

    public long LastTimeMs { get; }

    public string SearchText { get; }

    /// <summary>隔行底色：按当前筛选与排序后的可见顺序，奇数行显示一层圆角底色。</summary>
    public Visibility AlternateVisibility =>
        _isAlternate ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? Avatar
    {
        get
        {
            if (!_avatarStarted)
            {
                _avatarStarted = true;
                _avatar = _avatarUrl.Length > 0 ? MessageRow.ImageOf(_avatarUrl) : null;
            }

            return _avatar;
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _selectionChanged(this, value);
            }
        }
    }

    /// <summary>设置清单由另一处改动时同步勾选显示，不再反向写回设置。</summary>
    public void SetSelectedFromSettings(bool value)
    {
        if (_isSelected == value)
        {
            return;
        }

        _isSelected = value;
        OnPropertyChanged(nameof(IsSelected));
    }

    public void SetAlternate(bool value)
    {
        if (_isAlternate == value)
        {
            return;
        }

        _isAlternate = value;
        OnPropertyChanged(nameof(AlternateVisibility));
    }
}

public partial class SettingsViewModel
{
    /// <summary>
    /// 建立某个方向的聊天选择列表：先按当前会话顺序列出所有已知聊天，再补上已启用但
    /// 当前会话列表里没有的标题快照，确保旧选择仍可取消。
    /// </summary>
    public List<ShareAutoSaveChatChoice> BuildShareAutoSaveChatChoices(
        ShareAutoSaveDirection direction,
        IReadOnlyDictionary<string, ImConversation>? knownIdentities = null)
    {
        ObservableCollection<ShareAutoSaveChat> source = direction == ShareAutoSaveDirection.Incoming
            ? AppSettingsVM.ShareAutoSaveIncomingChats
            : AppSettingsVM.ShareAutoSaveOutgoingChats;

        var selectedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (ShareAutoSaveChat chat in source)
        {
            if (!string.IsNullOrWhiteSpace(chat.Id))
            {
                selectedIds.Add(chat.Id);
            }
        }

        var choices = new List<ShareAutoSaveChatChoice>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (MessageRow row in MessagesVM.Rows)
        {
            string id = row.Conversation.Id;
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
            {
                continue;
            }

            ImConversation? cached = null;
            knownIdentities?.TryGetValue(id, out cached);
            choices.Add(CreateShareAutoSaveChatChoice(
                direction, id, row.Conversation, cached, null, selectedIds.Contains(id)));
        }

        foreach (ShareAutoSaveChat chat in source)
        {
            if (string.IsNullOrWhiteSpace(chat.Id) || !seen.Add(chat.Id))
            {
                continue;
            }

            ImConversation? cached = null;
            knownIdentities?.TryGetValue(chat.Id, out cached);
            choices.Add(CreateShareAutoSaveChatChoice(
                direction, chat.Id, null, cached, chat, isSelected: true));
        }

        return choices;
    }

    private ShareAutoSaveChatChoice CreateShareAutoSaveChatChoice(
        ShareAutoSaveDirection direction,
        string conversationId,
        ImConversation? current,
        ImConversation? cached,
        ShareAutoSaveChat? saved,
        bool isSelected)
    {
        int type = current?.Type > 0
            ? current.Type
            : cached?.Type > 0
                ? cached.Type
                : saved?.Type ?? 0;
        string displayTitle = PickShareAutoSaveTitle(current, cached, saved?.Title);
        if (displayTitle.Length == 0)
        {
            displayTitle = Strings.Get("Settings_ShareAutoSaveUnknownChat");
        }

        string kind = type == 2
            ? Strings.Get("Settings_ShareAutoSaveChatKindGroup")
            : Strings.Get("Settings_ShareAutoSaveChatKindDirect");
        string initials = displayTitle[..1];
        string avatarUrl = PickShareAutoSaveAvatar(current, cached);
        long lastTimeMs = current is { LastTimeMs: > 0 }
            ? current.LastTimeMs
            : cached?.LastTimeMs ?? 0;
        string searchText = BuildShareAutoSaveSearchText(displayTitle, current, cached, saved?.Title);

        return new ShareAutoSaveChatChoice(
            conversationId, displayTitle, type, kind, initials, avatarUrl,
            lastTimeMs, searchText, isSelected,
            (choice, selected) =>
            {
                var snapshot = new ShareAutoSaveChat
                {
                    Id = choice.ConversationId,
                    Title = choice.Title,
                    Type = choice.Type,
                };
                if (direction == ShareAutoSaveDirection.Incoming)
                {
                    AppSettingsVM.SetShareAutoSaveIncoming(snapshot, selected);
                }
                else
                {
                    AppSettingsVM.SetShareAutoSaveOutgoing(snapshot, selected);
                }
            });
    }

    private static string PickShareAutoSaveTitle(
        ImConversation? current,
        ImConversation? cached,
        string? savedTitle)
    {
        string title = KnownTitleOf(current);
        if (title.Length > 0)
        {
            return title;
        }

        title = KnownTitleOf(cached);
        if (title.Length > 0)
        {
            return title;
        }

        return !string.IsNullOrWhiteSpace(savedTitle) ? savedTitle.Trim() : string.Empty;
    }

    private static string KnownTitleOf(ImConversation? chat)
    {
        if (chat is null)
        {
            return string.Empty;
        }

        string title = chat.Title?.Trim() ?? string.Empty;
        if (title.Length > 0 && !string.Equals(title, "抖音用户", StringComparison.Ordinal))
        {
            return title;
        }

        string nickname = chat.Nickname?.Trim() ?? string.Empty;
        return nickname.Length > 0 && !string.Equals(nickname, "抖音用户", StringComparison.Ordinal)
            ? nickname
            : string.Empty;
    }

    private static string PickShareAutoSaveAvatar(ImConversation? current, ImConversation? cached)
    {
        string avatar = current?.AvatarUrl?.Trim() ?? string.Empty;
        return avatar.Length > 0 ? avatar : cached?.AvatarUrl?.Trim() ?? string.Empty;
    }

    private static string BuildShareAutoSaveSearchText(
        string displayTitle,
        ImConversation? current,
        ImConversation? cached,
        string? savedTitle)
    {
        var parts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Add(displayTitle);
        Add(KnownTitleOf(current));
        Add(current?.Nickname);
        Add(KnownTitleOf(cached));
        Add(cached?.Nickname);
        Add(savedTitle);
        return string.Join('\n', parts);

        void Add(string? value)
        {
            string text = value?.Trim() ?? string.Empty;
            if (text.Length > 0 &&
                !string.Equals(text, "抖音用户", StringComparison.Ordinal) &&
                seen.Add(text))
            {
                parts.Add(text);
            }
        }
    }
}
