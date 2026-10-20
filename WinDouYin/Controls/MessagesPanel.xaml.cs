using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.Core;
using WinDouYin.Native;
using WinDouYin.ViewModels;
using WinDouYin.Views;

namespace WinDouYin.Controls;
/// 账号菜单 →「消息」右侧面板：会话列表 → 点进去是聊天窗（历史/翻页/发送），
/// 输入条上一枚表情键开官方表情与官方表情包。写链的材料来自登录时捞的 guard 材料。
/// </summary>
public sealed partial class MessagesPanel : UserControl
{
    private const int EmojiPerRow = 8;
    private const int EmojiSize = 18;
    private const int EmojiAscent = 14;

    /// <summary>表情标签字符的起点：输入框里图后面跟一个 1px 透明字符，取正文时还原成码。</summary>
    private const char EmojiTagBase = '\uE000';

    private bool _emojiBuilt;
    private bool _sending;

    public MessagesPanel()
    {
        InitializeComponent();
    }

    public MessagesViewModel Messages { get; } = new();

    public event EventHandler? CloseRequested;

    /// <summary>点开聊天里的分享卡：把视频 id 与可选的评论上下文交给宿主去取详情/开详情页。</summary>
    public event EventHandler<ShareOpenEventArgs>? ShareOpenRequested;

    public async Task OpenAsync()
    {
        PickerPanel.Visibility = Visibility.Collapsed;
        await Messages.LoadAsync();
        _ = PrefetchPickerAsync();
    }

    /// <summary>面板一开就把表情表/表情包取上（用户真去点表情时不再等）。失败就等打开时重试。</summary>
    private async Task PrefetchPickerAsync()
    {
        try
        {
            await Messages.EnsureEmojisAsync();
        }
        catch
        {
        }

        try
        {
            if (FeedService.Feed.IsLoggedIn)
            {
                await Messages.EnsureStickersAsync();
                await Messages.EnsureFavoritesAsync();
            }
        }
        catch
        {
        }
    }

    /// <summary>收起面板：聊天窗也一并收掉，下次打开回到会话列表。</summary>
    public void Close()
    {
        PickerPanel.Visibility = Visibility.Collapsed;
        Messages.CloseChat();
        ClearInput();
    }

    public void Reset()
    {
        PickerPanel.Visibility = Visibility.Collapsed;
        ClearInput();
        Messages.Reset();
    }

    private async void OnConversationClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not MessageRow row)
        {
            return;
        }

        PickerPanel.Visibility = Visibility.Collapsed;
        await Messages.OpenChatAsync(row);
        ScrollChatToEnd();
    }

    private void OnChatBackClick(object sender, RoutedEventArgs e)
    {
        PickerPanel.Visibility = Visibility.Collapsed;
        Messages.CloseChat();
    }

    private void OnShareTapped(object sender, TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || id.Length == 0)
        {
            return;
        }

        e.Handled = true;

        // 视频列表取当前会话里已加载的分享卡（按聊天顺序、同一条视频只留一次），
        // 带着它进详情页，上一/下一就在这组上下文里走。
        var context = new List<SharedVideoRef>();
        SharedReviewArgs? review = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (ChatMessageRow row in Messages.ChatRows)
        {
            if (row.ShareVideoId.Length == 0 || !seen.Add(row.ShareVideoId))
            {
                continue;
            }

            context.Add(new SharedVideoRef(row.ShareVideoId, row.ReviewArgs));
            if (row.ShareVideoId == id)
            {
                review = row.ReviewArgs;
            }
        }

        ShareOpenRequested?.Invoke(this, new ShareOpenEventArgs(id, review, context));
    }

    private void OnPanelCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private async void OnOlderClick(object sender, RoutedEventArgs e) =>
        await Messages.LoadOlderAsync();

    private async void OnEmojiToggleClick(object sender, RoutedEventArgs e)
    {
        if (PickerPanel.Visibility == Visibility.Visible)
        {
            PickerPanel.Visibility = Visibility.Collapsed;
            return;
        }

        PickerPanel.Visibility = Visibility.Visible;
        await RefreshPickerAsync();
    }

    private async void OnPickerTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (PickerPanel is null || PickerPanel.Visibility != Visibility.Visible)
        {
            return;
        }

        await RefreshPickerAsync();
    }

    private async Task RefreshPickerAsync()
    {
        bool stickers = StickerTab.IsSelected;
        EmojiPane.Visibility = stickers ? Visibility.Collapsed : Visibility.Visible;
        StickerPane.Visibility = stickers ? Visibility.Visible : Visibility.Collapsed;
        if (stickers)
        {
            await Messages.ShowStickerPaneAsync(SelectedStickerPane());
        }
        else
        {
            await ShowEmojiAsync();
        }
    }

    private StickerSource SelectedStickerPane()
    {
        if (StickerPane is null)
        {
            return StickerSource.Trending;
        }

        if (RecentStickerTab.IsSelected)
        {
            return StickerSource.Recent;
        }

        if (FavoriteStickerTab.IsSelected)
        {
            return StickerSource.Favorite;
        }

        return SearchStickerTab.IsSelected ? StickerSource.Search : StickerSource.Trending;
    }

    private async void OnStickerTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (StickerPane is null || StickerPane.Visibility != Visibility.Visible)
        {
            return;
        }

        await Messages.ShowStickerPaneAsync(SelectedStickerPane());
    }

    private async void OnStickerMoreClick(object sender, RoutedEventArgs e) =>
        await Messages.LoadMoreStickersAsync();

    private async void OnStickerSearchClick(object sender, RoutedEventArgs e) =>
        await Messages.SearchStickersAsync(StickerSearchBox.Text);

    private async void OnStickerSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        e.Handled = true;
        await Messages.SearchStickersAsync(StickerSearchBox.Text);
    }

    private async void OnStickerClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id }
            && Messages.StickerItems.FirstOrDefault(s => s.Id == id) is { } item)
        {
            await SendStickerAsync(item.Sticker);
        }
    }

    private async void OnStickerFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string id })
        {
            await Messages.ToggleStickerFavoriteAsync(id);
        }
    }

    private async Task ShowEmojiAsync()
    {
        if (_emojiBuilt)
        {
            SetPickerStatus(string.Empty);
            return;
        }

        SetPickerStatus("正在读取官方表情…");
        try
        {
            IReadOnlyList<NativeEmoji> list = await Messages.EnsureEmojisAsync();
            if (list.Count == 0)
            {
                SetPickerStatus("表情表是空的");
                return;
            }

            BuildEmojiRows(list);
            _emojiBuilt = true;
            SetPickerStatus(string.Empty);
        }
        catch (Exception ex)
        {
            SetPickerStatus("表情读取失败：" + ex.Message);
        }
    }

    private void BuildEmojiRows(IReadOnlyList<NativeEmoji> list)
    {
        EmojiHost.Children.Clear();
        var rows = new StackPanel { Spacing = 2 };
        StackPanel? row = null;
        for (int i = 0; i < list.Count; i++)
        {
            if (i % EmojiPerRow == 0)
            {
                row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
                rows.Children.Add(row);
            }

            NativeEmoji emoji = list[i];
            var button = new Button
            {
                Width = 34,
                Height = 34,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = new Image
                {
                    Width = 24,
                    Height = 24,
                    Source = new BitmapImage(new Uri(emoji.ImageUrl)),
                },
            };
            ToolTipService.SetToolTip(button, emoji.Code);
            button.Click += async (_, _) => await InsertEmojiAsync(emoji);
            row!.Children.Add(button);
        }

        EmojiHost.Children.Add(rows);
    }

    private void SetPickerStatus(string text)
    {
        PickerStatus.Text = text;
        PickerStatus.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 插一个官方表情（真图片 + 透明标签）。图先转 PNG——RichEditBox.InsertImage 不认图床给的 webp
    /// （见 <see cref="EmojiImage"/>）。
    /// </summary>
    private async Task InsertEmojiAsync(NativeEmoji emoji)
    {
        int index = EmojiCatalog.IndexOf(emoji);
        if (index < 0 || index > char.MaxValue - EmojiTagBase)
        {
            return;
        }

        byte[]? png = await EmojiImage.LoadPngAsync(emoji.ImageUrl);
        if (png is null)
        {
            SetPickerStatus("这个表情的图取不到");
            return;
        }

        try
        {
            ITextSelection selection = ChatInput.Document.Selection;
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(png.AsBuffer());
            stream.Seek(0);
            selection.InsertImage(EmojiSize, EmojiSize, EmojiAscent, VerticalCharacterAlignment.Baseline, emoji.Code, stream);

            selection.SetText(TextSetOptions.None, ((char)(EmojiTagBase + index)).ToString());
            selection.CharacterFormat.Size = 1;
            selection.CharacterFormat.ForegroundColor = Microsoft.UI.Colors.Transparent;
            selection.Collapse(false);

            ITextCharacterFormat normal = ChatInput.Document.GetDefaultCharacterFormat();
            selection.CharacterFormat.Size = normal.Size;
            selection.CharacterFormat.ForegroundColor = normal.ForegroundColor;

            ChatInput.Focus(FocusState.Programmatic);
            UpdateSendState();
        }
        catch (Exception ex)
        {
            SetPickerStatus("这个表情插不进去：" + ex.Message);
        }
    }

    /// <summary>取输入框正文：标签字符还原成 [码]，图片占位符与段落符丢掉。</summary>
    private static string ChatBoxText(RichEditBox box)
    {
        box.Document.GetText(TextGetOptions.None, out string raw);
        var text = new System.Text.StringBuilder();
        foreach (char c in raw)
        {
            int index = c - EmojiTagBase;
            string code = EmojiCatalog.CodeAt(index);
            if (code.Length > 0)
            {
                text.Append(code);
                continue;
            }

            if (c is '\r' or '\n' or '\uFFFC')
            {
                continue;
            }

            text.Append(c);
        }

        return text.ToString();
    }

    private void OnChatInputTextChanged(object sender, RoutedEventArgs e) => UpdateSendState();

    private async void OnChatInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        if (shift)
        {
            return;   // Shift+Enter 换行
        }

        e.Handled = true;
        await SendAsync();
    }

    private async void OnSendClick(object sender, RoutedEventArgs e) => await SendAsync();

    private async Task SendAsync()
    {
        if (_sending)
        {
            return;
        }

        string text = ChatBoxText(ChatInput).Trim();
        if (text.Length == 0)
        {
            return;
        }

        _sending = true;
        UpdateSendState();
        bool ok = await Messages.SendTextAsync(text);
        if (ok)
        {
            ClearInput();
            PickerPanel.Visibility = Visibility.Collapsed;
            ScrollChatToEnd();
        }

        _sending = false;
        UpdateSendState();
    }

    private async Task SendStickerAsync(NativeImSticker sticker)
    {
        if (_sending)
        {
            return;
        }

        _sending = true;
        UpdateSendState();
        bool ok = await Messages.SendStickerAsync(sticker);
        if (ok)
        {
            PickerPanel.Visibility = Visibility.Collapsed;
            ScrollChatToEnd();
        }

        _sending = false;
        UpdateSendState();
    }

    private void ClearInput()
    {
        ChatInput.Document.SetText(TextSetOptions.None, string.Empty);
        UpdateSendState();
    }

    private void UpdateSendState()
    {
        ChatInput.Document.GetText(TextGetOptions.None, out string raw);
        bool hasContent = raw.Replace("\r", string.Empty).Replace("\n", string.Empty).Length > 0;
        SendButton.IsEnabled = !_sending && hasContent;
    }

    private void ScrollChatToEnd()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (Messages.ChatRows.Count > 0)
            {
                ChatList.ScrollIntoView(Messages.ChatRows[^1]);
            }
        });
    }
}

/// <summary>按消息种类挑气泡模板：系统提示居中，自己的靠右，别人的靠左。</summary>
public sealed partial class ChatTemplateSelector : DataTemplateSelector
{
    public DataTemplate? IncomingTemplate { get; set; }

    public DataTemplate? OutgoingTemplate { get; set; }

    public DataTemplate? SystemTemplate { get; set; }

    protected override DataTemplate SelectTemplateCore(object item) =>
        item is ChatMessageRow row
            ? row.IsSystem
                ? SystemTemplate ?? IncomingTemplate!
                : row.IsMine ? OutgoingTemplate ?? IncomingTemplate! : IncomingTemplate!
            : IncomingTemplate!;

    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container) =>
        SelectTemplateCore(item);
}
