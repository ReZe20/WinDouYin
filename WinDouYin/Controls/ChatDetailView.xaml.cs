using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WinDouYin.ViewModels;

namespace WinDouYin.Controls;

/// <summary>
/// 聊天详情页的视图壳。只在当前会话打开期间存在；返回列表后随未缓存的
/// <see cref="Views.ChatDetailFramePage"/> 一起释放，不再常驻 MessagesPanel。
/// </summary>
public sealed partial class ChatDetailView : UserControl
{
    private readonly ChatMessageElementFactory _messageFactory;
    private bool _released;

    internal ChatDetailView(MessagesPanel owner)
    {
        Owner = owner;

        // 模板、样式与选择器仍由 MessagesPanel 统一持有定义；这里只挂本页真正用到的
        // 三项共享资源，不把整本资源（包括对话框和群成员集合源）复制进每份聊天页。
        var resources = new ResourceDictionary();
        foreach (string key in new[]
                 {
                     "InverseVisibility",
                     "MessagesStickerThumbSelector",
                     "ChatTemplateSelector",
                 })
        {
            if (owner.Resources.ContainsKey(key))
            {
                resources[key] = owner.Resources[key];
            }
        }

        _messageFactory = new ChatMessageElementFactory
        {
            Selector = resources["ChatTemplateSelector"] as ChatTemplateSelector,
        };
        resources["ChatMessageElementFactory"] = _messageFactory;

        Resources = resources;
        InitializeComponent();
        Unloaded += (_, _) =>
        {
            if (!Owner.IsCurrentChatView(this))
            {
                DetachForRelease();
            }
        };
    }

    internal MessagesPanel Owner { get; }

    internal MessagesViewModel Messages => Owner.Messages;

    internal bool IsDetached => Owner.IsDetached;

    internal bool IsReleased => _released;

    private bool IsActive => !_released && Owner.IsCurrentChatView(this);

    internal Grid Root => ChatPane;

    internal ItemsRepeater MessageList => ChatList;

    internal ScrollViewer MessageScroll => ChatScroll;

#if HAS_UNO
    internal ChatInputBox Input => ChatInput;
#else
    internal RichEditBox Input => ChatInput;
#endif

    internal Flyout PickerMenu => PickerFlyout;

    internal Grid PickerPanel => PickerHost;

    internal Grid PickerContent => PickerContentHost;

    internal Border PickerBar => PickerResizeBar;

    internal TextBox PickerSearch => PickerSearchBox;

    internal SelectorBar PickerTabsBar => PickerTabs;

    internal SelectorBarItem EmojiTabItem => EmojiTab;

    internal SelectorBarItem RecentStickerTabItem => RecentStickerTab;

    internal SelectorBarItem FavoriteStickerTabItem => FavoriteStickerTab;

    internal SelectorBarItem TrendingStickerTabItem => TrendingStickerTab;

    internal SelectorBarItem SearchStickerTabItem => SearchStickerTab;

    internal ScrollViewer EmojiScroll => EmojiPane;

    internal TranslateTransform EmojiShift => EmojiPaneShift;

    internal ItemsRepeater EmojiList => EmojiRepeater;

    internal Grid StickerPanel => StickerPane;

    internal TranslateTransform StickerShift => StickerPaneShift;

    internal TextBlock PickerStatusText => PickerStatus;

    internal Border PendingCard => PendingImageCard;

    internal Image PendingThumb => PendingImageThumb;

    internal TextBlock PendingName => PendingImageName;

    internal TextBlock PendingSize => PendingImageSize;

    internal Button SendActionButton => SendButton;

    internal Flyout RenamePopup => RenameFlyout;

    internal Image RenameImage => RenamePreview;

    internal TextBox RenameInput => RenameBox;

    internal void WireEvents()
    {
        PickerContentHost.SizeChanged += (_, _) =>
        {
            if (IsActive)
            {
                Owner.UpdatePickerClip(this);
            }
        };
        ChatList.AddHandler(
            UIElement.ContextRequestedEvent,
            new Windows.Foundation.TypedEventHandler<UIElement, ContextRequestedEventArgs>((sender, args) =>
            {
                if (IsActive)
                {
                    Owner.OnChatRowContextRequested(sender, args);
                }
            }),
            handledEventsToo: false);
        ChatList.Loaded += (sender, args) =>
        {
            if (IsActive)
            {
                Owner.OnChatListLoaded(sender, args);
            }
        };

#if !HAS_UNO
        PickerFlyout.ShouldConstrainToRootBounds = true;
        ChatInput.IsTextPredictionEnabled = false;
        ChatList.AddHandler(
            UIElement.KeyDownEvent,
            new KeyEventHandler((sender, args) =>
            {
                if (IsActive)
                {
                    Owner.OnChatCopyKeyDown(sender, args);
                }
            }),
            handledEventsToo: true);
        ChatInput.Paste += (sender, args) =>
        {
            if (IsActive)
            {
                Owner.OnChatInputPaste(sender, args);
            }
        };
#endif
    }

    internal void HidePicker()
    {
        if (!_released && PickerFlyout.IsOpen)
        {
            PickerFlyout.Hide();
        }
    }

    internal void DetachForRelease()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        IsHitTestVisible = false;
        ChatList.ItemsSource = null;
        StickerList.ItemsSource = null;
        MergeList.ItemsSource = null;
        EmojiRepeater.ItemsSource = null;
        _messageFactory.Reset();
        Bindings.StopTracking();
        Content = null;
    }

    private void OnChatBackClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnChatBackClick(sender, e);
    }

    private void OnHistorySearchClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnHistorySearchClick(sender, e);
    }

    private void OnGroupMoreClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnGroupMoreClick(sender, e);
    }

    private void OnPanelCloseClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnPanelCloseClick(sender, e);
    }

    private void OnChatRowElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (IsActive) Owner.OnChatRowElementPrepared(sender, args);
    }

    private void OnChatRowElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (IsActive) Owner.OnChatRowElementClearing(sender, args);
    }

    private void OnComposerDragOver(object sender, DragEventArgs e)
    {
        if (IsActive) Owner.OnComposerDragOver(sender, e);
    }

    private void OnComposerDrop(object sender, DragEventArgs e)
    {
        if (IsActive) Owner.OnComposerDrop(sender, e);
    }

    private void OnReplyCancelClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnReplyCancelClick(sender, e);
    }

    private void OnChatInputTextChanged(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnChatInputTextChanged(sender, e);
    }

    private void OnChatInputPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (IsActive) Owner.OnChatInputPreviewKeyDown(sender, e);
    }

    private void OnChatInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (IsActive) Owner.OnChatInputKeyDown(sender, e);
    }

    private void OnPickerFlyoutOpened(object? sender, object e)
    {
        if (IsActive) Owner.OnPickerFlyoutOpened(sender, e);
    }

    private void OnPickerFlyoutClosed(object? sender, object e)
    {
        if (IsActive) Owner.OnPickerFlyoutClosed(sender, e);
    }

    private void ThemeRefresh_Opened(object sender, object e) =>
        App.ApplyFlyoutTheme(sender, e);

    private void OnRenameBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (IsActive) Owner.OnRenameBoxKeyDown(sender, e);
    }

    private void OnRenameSaveClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnRenameSaveClick(sender, e);
    }

    private void OnRenameCancelClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnRenameCancelClick(sender, e);
    }

    private void OnPickerBarPressed(object sender, PointerRoutedEventArgs e)
    {
        if (IsActive) Owner.OnPickerBarPressed(sender, e);
    }

    private void OnPickerBarMoved(object sender, PointerRoutedEventArgs e)
    {
        if (IsActive) Owner.OnPickerBarMoved(sender, e);
    }

    private void OnPickerBarReleased(object sender, PointerRoutedEventArgs e)
    {
        if (IsActive) Owner.OnPickerBarReleased(sender, e);
    }

    private void OnPickerBarCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (IsActive) Owner.OnPickerBarCaptureLost(sender, e);
    }

    private void OnPickerSearchTextChanged(object sender, TextChangedEventArgs args)
    {
        if (IsActive) Owner.OnPickerSearchTextChanged(sender, args);
    }

    private void OnPickerSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (IsActive) Owner.OnPickerSearchKeyDown(sender, e);
    }

    private void OnPickerTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (IsActive) Owner.OnPickerTabChanged(sender, args);
    }

    private void OnPickerTabItemTapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsActive) Owner.OnPickerTabItemTapped(sender, e);
    }

    private void OnEmojiTileClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnEmojiTileClick(sender, e);
    }

    private void OnStickerTileLoaded(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnStickerTileLoaded(sender, e);
    }

    private void OnStickerClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnStickerClick(sender, e);
    }

    private void OnStickerFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnStickerFavoriteClick(sender, e);
    }

    private void OnStickerRenameClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnStickerRenameClick(sender, e);
    }

    private void OnStickerMoreClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnStickerMoreClick(sender, e);
    }

    private void OnRemoveImageClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnRemoveImageClick(sender, e);
    }

    private void OnEmojiClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnEmojiClick(sender, e);
    }

    private void OnImageClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnImageClick(sender, e);
    }

    private void OnSendClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnSendClick(sender, e);
    }

    private void OnForwardSelectedClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnForwardSelectedClick(sender, e);
    }

    private void OnMergeForwardSelectedClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnMergeForwardSelectedClick(sender, e);
    }

    private void OnDeleteSelectedClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnDeleteSelectedClick(sender, e);
    }

    private void OnSelectCancelClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnSelectCancelClick(sender, e);
    }

    private void OnMergeBackClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnMergeBackClick(sender, e);
    }

    private void OnMergeCloseClick(object sender, RoutedEventArgs e)
    {
        if (IsActive) Owner.OnMergeCloseClick(sender, e);
    }
}

internal sealed record ChatDetailNavigationArgs(MessagesPanel Panel, ChatDetailView View);
