using CommunityToolkit.Mvvm.ComponentModel;
using System.IO;
using WinDouYin.Native;

namespace WinDouYin;

public sealed record VideoItem(string Id, string Desc, string Author, string PlayUrl, string CoverUrl, long CreateTime);

public sealed partial class ForYouViewModel : ObservableObject
{
    // 列表尾部的缓冲剩得比这还少，就顺手把下一页取回来：滑到底时永远接得上。
    // 阈值要大于单页条数（8），让预取在还剩一页多时就启动，把 900ms 间隔+网络藏在正在看的视频背后。
    private const int PrefetchThreshold = 12;

    // 每次翻页带出去给服务端的已推 id 窗口，和落盘保留的历史上限
    private const int PresentedWindow = 50;
    private const int HistoryCap = 400;

    // 跨进程记住看过哪些条：重启后拿最近这批当 presented_ids 发出去，服务端就不会重播上次的推荐
    private static readonly string HistoryPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "feed_seen.txt");

    private readonly List<VideoItem> _items = new();
    private readonly HashSet<string> _seenIds = new(StringComparer.Ordinal);
    private readonly List<string> _history = new();
    private int _index = -1;
    private Task? _fetching;

    [ObservableProperty]
    private VideoItem? current;

    /// <summary>下一条：播放组件拿它做预载（静音候场），滚动到它时即刻切换。</summary>
    [ObservableProperty]
    private VideoItem? next;

    [ObservableProperty]
    private string status = string.Empty;

    /// <summary>信息区作者行上的相对时间（"1天前"），跟着当前条目走。</summary>
    [ObservableProperty]
    private string timeText = string.Empty;

    public ForYouViewModel()
    {
        LoadHistory();
        _ = MoveNextAsync();
    }

    /// <summary>下一条：先走已取到的列表；列表见底才等翻页结果（多半是预取已经在取的那一根）。</summary>
    public async Task MoveNextAsync()
    {
        if (_index + 1 >= _items.Count)
        {
            await FillAsync();
        }

        if (_index + 1 < _items.Count)
        {
            Current = _items[++_index];
            PrefetchIfNearEnd();
        }
    }

    /// <summary>上一条：只在已取到的列表里回退，不发请求。</summary>
    public void MovePrevious()
    {
        if (_index > 0)
        {
            Current = _items[--_index];
        }
    }

    // 播放层没有可订阅的失败事件，那就在状态文本里带上方括号位置：
    // 黑屏但方括号有数字 = 地址已下发、是播放器的问题；没有数字 = 压根没取到可播条目
    partial void OnCurrentChanged(VideoItem? value)
    {
        if (value is not null)
        {
            Status = FeedService.Feed.Session + " [" + (_index + 1) + "/" + _items.Count + "]";
        }

        TimeText = value is null ? string.Empty : RelativeTime.Format(value.CreateTime);
        UpdateNext();
    }

    /// <summary>列表里下一条的指针；还没取到下一条（列表见底）时为 null，预载随之暂停。</summary>
    private void UpdateNext() => Next = _index >= 0 && _index + 1 < _items.Count ? _items[_index + 1] : null;

    /// <summary>快划到末尾时就该动手：剩的不足一截缓冲就后台翻页，不等划到底现发请求。</summary>
    private void PrefetchIfNearEnd()
    {
        if (_items.Count - 1 - _index <= PrefetchThreshold)
        {
            _ = EnsureFetchAsync();
        }
    }

    /// <summary>已在取的那次复用同一根任务（预取与见底等待共用），不叠第二个请求。</summary>
    private Task EnsureFetchAsync()
    {
        if (_fetching is null || _fetching.IsCompleted)
        {
            _fetching = FetchPageAsync();
        }

        return _fetching;
    }

    private async Task FetchPageAsync()
    {
        // 把最近看过的 id 交给服务端（presented_ids），让它别再回吐旧条目；_history 跨进程保留，重启也接得上
        var presented = new List<string>();
        for (int i = Math.Max(0, _history.Count - PresentedWindow); i < _history.Count; i++)
        {
            presented.Add(_history[i]);
        }

        IReadOnlyList<NativeCard> page = await FeedService.Feed.NextPageAsync(presented, CancellationToken.None);
        bool grew = false;
        foreach (NativeCard card in page)
        {
            // _seenIds.Add 返回 false 表示这条历史里已经推过——跳过，杜绝跨会话的重复条目
            if (card.Play.Length > 0 && _seenIds.Add(card.Id))
            {
                _items.Add(new VideoItem(card.Id, card.Desc, card.Author, card.Play, card.Cover, card.CreateTime));
                _history.Add(card.Id);
                grew = true;
            }
        }

        if (grew)
        {
            SaveHistory();
        }

        // 列表长了，原先"没有下一条"的可能就有了：预载跟着补上
        UpdateNext();
        Status = FeedService.Feed.Session;
    }

    /// <summary>启动时读回历史：填 _seenIds（去重）和 _history（presented_ids 的种子）。</summary>
    private void LoadHistory()
    {
        try
        {
            if (!File.Exists(HistoryPath))
            {
                return;
            }

            foreach (string line in File.ReadAllLines(HistoryPath))
            {
                string id = line.Trim();
                if (id.Length > 0 && _seenIds.Add(id))
                {
                    _history.Add(id);
                }
            }
        }
        catch (IOException)
        {
            /* 读不到就当没历史，最坏是重启重播一次，不影响播放 */
        }
    }

    /// <summary>落盘前裁到 HistoryCap，避免文件无限涨；写失败静默（进度记录而已）。</summary>
    private void SaveHistory()
    {
        try
        {
            if (_history.Count > HistoryCap)
            {
                _history.RemoveRange(0, _history.Count - HistoryCap);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath)!);
            File.WriteAllLines(HistoryPath, _history);
        }
        catch (IOException)
        {
            /* 同上 */
        }
    }

    /// <summary>列表见底、又没有预取接上时才走到这：等本次结果，最多连着翻 3 页。</summary>
    private async Task FillAsync()
    {
        for (int attempt = 0; attempt < 3 && _index + 1 >= _items.Count; attempt++)
        {
            await EnsureFetchAsync();
        }
    }
}
