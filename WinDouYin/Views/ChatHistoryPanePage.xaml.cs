using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.System;
using WinDouYin.ViewModels;

namespace WinDouYin.Views;

/// <summary>
/// 会话内历史搜索页：装进 MessagesPanel 的 RightSplit.Pane 里的 Frame，
/// NavigationCacheMode=Required（x:Class 所在 XAML 声明）——面板实例常驻，翻来翻去不重建。
/// 搜索/筛选/空态这些只动 VM 的活在本页做；按锚点重开会话、定位高亮、缩略图取图日志
/// 要动宿主 ChatList 与计数，抛事件交回 MessagesPanel。
/// </summary>
public sealed partial class ChatHistoryPanePage : Page
{
    public ChatHistoryPanePage()
    {
        InitializeComponent();
    }

    public MessagesViewModel Messages => ((App)Application.Current).ViewModel.MessagesVM;

    /// <summary>点一条文字命中：宿主收面板、按锚点重开会话并滚过去高亮。</summary>
    public event Action<MessageSearchHit>? TextHitRequested;

    /// <summary>点一格缩略图：与文字命中同一条落点链。</summary>
    public event Action<HistoryMediaItem>? MediaHitRequested;

    /// <summary>某格该取图了（Loaded / ElementPrepared 两条来源），宿主做幂等取图与诊断计数。</summary>
    public event Action<string, HistoryMediaItem>? ThumbRequested;

    public void FocusSearch() => HistorySearchBox.Focus(FocusState.Programmatic);

    private void OnHistorySearchCloseClick(object sender, RoutedEventArgs e) =>
        Messages.CloseHistorySearch();

    private void OnHistoryFilterClick(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string tag })
        {
            return;
        }

        Messages.ToggleHistoryFilter(tag switch
        {
            "Text" => MessageKindFilter.Text,
            "Sticker" => MessageKindFilter.Sticker,
            "Photo" => MessageKindFilter.Photo,
            "Share" => MessageKindFilter.Share,
            "Merge" => MessageKindFilter.Merge,
            _ => MessageKindFilter.All,
        });
    }

    private void OnHistoryMediaLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && MediaItemOf(element) is { } item)
        {
            ThumbRequested?.Invoke("loaded", item);
        }
    }

    private void OnHistoryMediaPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (Messages.HistoryMedia is { } items && args.Index >= 0 && args.Index < items.Count)
        {
            ThumbRequested?.Invoke("prepared", items[args.Index]);
        }
    }

    private static HistoryMediaItem? MediaItemOf(FrameworkElement element) =>
        element.Tag as HistoryMediaItem ?? element.DataContext as HistoryMediaItem;

    private void OnHistoryMediaClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && MediaItemOf(element) is { } item)
        {
            MediaHitRequested?.Invoke(item);
        }
    }

    private void OnHistorySearchTextChanged(object sender, TextChangedEventArgs args)
    {
        if (sender is TextBox box)
        {
            _ = Messages.SearchHistoryAsync(box.Text);
        }
    }

    private void OnHistorySearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            Messages.CloseHistorySearch();
            e.Handled = true;
            return;
        }

        if (e.Key == VirtualKey.Enter && sender is TextBox box)
        {
            _ = Messages.SearchHistoryAsync(box.Text, immediate: true);
            e.Handled = true;
        }
    }

    private void OnHistoryResultClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is MessageSearchHit hit)
        {
            TextHitRequested?.Invoke(hit);
        }
    }
}
