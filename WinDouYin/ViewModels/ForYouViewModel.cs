using CommunityToolkit.Mvvm.ComponentModel;
using System.IO;
using WinDouYin.Contracts;
using WinDouYin.Service;

namespace WinDouYin;

/// <summary>
/// 推荐流里的一条。计数在报文里是裸整数，右侧竖排要的是"12.4w"这种，
/// 所以在这里预格式化成属性给 x:Bind 直接吃，不引转换器。
/// Qualities 是这条视频的清晰度档位（从高到低，外带"默认流是哪一档"），"清晰度"菜单照它铺。
/// </summary>
public sealed record VideoItem(
    string Id, string Desc, string Author, string PlayUrl, string CoverUrl, long CreateTime,
    string SecUid, string AuthorId, string Avatar, int Digg, int Comment, int Collect, int Share, int Width, int Height,
    VideoQualitySet Qualities, string Music = "", string FriendRecommender = "",
    string MusicId = "", string MusicCover = "",
    // 右缘刻度条与悬停卡吃这两笔：Liked 是报文的 user_digged（那一根的红色动作档），DurationMs 是卡右下的时长角标
    int DurationMs = 0, bool Liked = false,
    // 合集归属（卡片自带 mix_info）：非空即这条在某个合集里，视频页信息区那行与合集二级页吃这四项
    string MixId = "", string MixName = "", int MixEpisode = 0, int MixTotal = 0,
    // 进度条帧预览（video.big_thumbs）：随卡片一起带进来，标准页绑定后预取整组雪碧图
    SeekPreview? PreviewSprite = null,
    // 广告条目（feed 的 is_ads / raw_ad_data 认出来的；右侧刻度条标绿）
    bool IsAd = false)
{
    public string DiggText => CountText.Format(Digg);

    public string CommentText => CountText.Format(Comment);

    public string CollectText => CountText.Format(Collect);

    public string ShareText => CountText.Format(Share);
}

public sealed partial class ForYouViewModel : ObservableObject
{
    // 列表尾部的缓冲剩得比这还少，就顺手把下一页取回来：滑到底时永远接得上。
    // 阈值要大于单页条数（8），让预取在还剩一页多时就启动，把 900ms 间隔+网络藏在正在看的视频背后。
    private const int PrefetchThreshold = 12;

    // 每次翻页带出去给服务端的已推 id 窗口，和落盘保留的历史上限。
    // 窗口实测过 50/200：匿名会话的返回池几乎全落在历史里，服务端只按 presented_ids 去重，
    // 带 50 时一批 20 条里净新增 0~3 条，带 200 才稳定起来；再大就是 4KB 以上的 URL，没测过别乱加。
    private const int PresentedWindow = 200;
    private const int HistoryCap = 400;

    // 一批并发几发翻页：单发只回 2~6 条，并发 4 发实测净新增速率约是串行的两倍
    private const int BurstFanout = 4;

    // 取数抛了之后缓多久再试一把：这条链没人接异常，卡一拍比连着打服务端强
    private const int FetchRetryDelayMs = 1200;

    // 跨进程记住看过哪些条：重启后拿最近这批当 presented_ids 发出去，服务端就不会重播上次的推荐
    private static readonly string HistoryPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "feed_seen.txt");

    private readonly List<VideoItem> _items = new();
    private readonly HashSet<string> _seenIds = new(StringComparer.Ordinal);
    private readonly List<string> _history = new();
    // 取回但还没真正播放的可播卡片——启动空当垫底用，播过一条就划掉一条。
    private readonly List<VideoItem> _unplayed = new();
    // 探针：列表里所有条目字符串的估算占用（UTF-16，含记录头），和 feed.items 一起报给 MemoryProbe。
    private long _itemBytes;
    private int _index = -1;
    private Task? _fetching;

    // AOT 收口：[ObservableProperty] 走 partial 属性而不是字段。字段式生成的代码要靠运行时反射拿
    // 属性信息，WinUI 3 / Native AOT 下不兼容（警告 MVVMTK0045）；partial 属性让源生成器把
    // INotifyPropertyChanged 与 WinRT 投影都直接写死在编译期，OnXxxChanged 钩子名不变。
    [ObservableProperty]
    public partial VideoItem? Current { get; set; }

    /// <summary>下一条：播放组件拿它做预载（静音候场），滚动到它时即刻切换。</summary>
    [ObservableProperty]
    public partial VideoItem? Next { get; set; }

    [ObservableProperty]
    public partial string Status { get; set; } = string.Empty;

    public ForYouViewModel()
    {
        LoadHistory();
        LoadUnplayed();
        // 不在构造里推进首条：那发 Current 通知早于页面订阅，且会和 x:Bind 落位的装载撞车
        // （同一条连装两次、第二次按候场意图暂停，画面停首帧）。改由 ForYouPage 进场后调 StartAsync。
    }

    /// <summary>页面进场、订阅已建好之后才推首条：缓存垫底与网络回来都走这一条路。</summary>
    public Task StartAsync() => MoveNextAsync();

    /// <summary>
    /// 启动空当垫底：把上次取回、还没真正播放过的卡片先装进列表。
    /// 这些 id 本来就在 feed_seen.txt 里（取回过），LoadHistory 已把它们记进 _seenIds/_history，
    /// 所以这里不再往那两本账加——只把可播卡片装进 _items 垫空当，免得取数把它们当新条目重推。
    /// </summary>
    private void LoadUnplayed()
    {
        foreach (VideoItem v in FeedUnplayedCache.Load())
        {
            // 缓存内理论上无重复；保险起见按 id 挡一道，别把同一条装两遍。
            if (_unplayed.Any(x => string.Equals(x.Id, v.Id, StringComparison.Ordinal)))
            {
                continue;
            }

            _items.Add(v);
            _unplayed.Add(v);
            _itemBytes += ItemBytesOf(v);
        }

        UpdateProbe();

        // 上次写盘时没来得及补图的条目，启动后接着补（已命中磁盘的会被 Prefetch 直接跳过）。
        if (_unplayed.Count > 0)
        {
            PrefetchUnplayedSprites();
        }
    }

    /// <summary>下一条：先走已取到的列表；列表见底才等翻页结果（多半是预取已经在取的那一根）。
    /// 取数抛了不能就这么走掉——这条链是 `_ = MoveNextAsync()` 起的火，异常没人接，
    /// 表现出来就是"点了没反应、一片黑"。落一条日志，缓一拍再试一把，还不行就等下一次动作。</summary>
    public async Task MoveNextAsync()
    {
        // 等取数期间用户可能已经拖拽落位/换过台：回来时索引要是变了，这一发就作废。
        // 不作废的话会基于新索引再往前推一条（快滑时就是多跳一条/两套换台撞在一起）。
        int startIndex = _index;

        if (_index + 1 >= _items.Count)
        {
            try
            {
                await FillAsync();
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 推荐取数抛了 " + ex.GetType().Name + " · " + ex.Message);
                await Task.Delay(FetchRetryDelayMs);
                try
                {
                    await EnsureFetchAsync();
                }
                catch (Exception again)
                {
                    MfLog.Write("app: 再试又抛了 " + again.GetType().Name + " · " + again.Message);
                }
            }
        }

        if (_index != startIndex)
        {
            return;
        }

        if (_index + 1 < _items.Count)
        {
            MfLog.Write($"app: 推荐下一跳 {_index}→{_index + 1} / {_items.Count}");   // 临时探针
            Current = _items[++_index];
            PrefetchIfNearEnd();
        }
        else
        {
            MfLog.Write($"app: 推荐下一跳落空 index={_index} count={_items.Count}");   // 临时探针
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

    /// <summary>当前索引：宿主做跟手拖拽切换时需要直接定位，不经过 Current 变更通知。</summary>
    public int CurrentIndex => _index;

    /// <summary>已取到几条：视频页右侧那列播放列表刻度条按它摆（上限见取数那一路）。</summary>
    public int Count => _items.Count;

    /// <summary>按当前索引的偏移取条目：-1 上一条，+1 下一条，0 当前条。</summary>
    public VideoItem? ItemAt(int offset)
    {
        int idx = _index + offset;
        return idx >= 0 && idx < _items.Count ? _items[idx] : null;
    }

    /// <summary>直接跳到某一条：仅用于拖拽切换完成后的最终落位。</summary>
    public void GoToIndex(int index)
    {
        if (index < 0 || index >= _items.Count || index == _index)
        {
            return;
        }

        _index = index;
        Current = _items[index];

        // 拖拽落位不走 MoveNextAsync，快划到列表尾部时预取得在这里补一脚
        PrefetchIfNearEnd();
    }

    /// <summary>
    /// 从别处的列表（右侧面板的合集目录）点进来的一条：**已经在账上就直接跳**；
    /// 不在就插到当前条后面再跳——往回滚还是原来那条，也不会把整条推荐流的历史打乱。
    /// 去重与历史两本账同步记上，后续翻页不会把它当新条目再推一次。
    /// </summary>
    public void PlayExternal(VideoCard card)
    {
        if (card.Id.Length == 0 || card.Play.Length == 0)
        {
            return;
        }

        for (int i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].Id, card.Id, StringComparison.Ordinal))
            {
                GoToIndex(i);
                return;
            }
        }

        var item = ItemOf(card);
        int at = _index < 0 ? 0 : _index + 1;
        _items.Insert(at, item);
        _itemBytes += ItemBytesOf(item);
        _seenIds.Add(card.Id);
        _history.Add(card.Id);
        _index = at;
        Current = item;
        PrefetchIfNearEnd();
    }

    // 播放层没有可订阅的失败事件，那就在状态文本里带上方括号位置：
    // 黑屏但方括号有数字 = 地址已下发、是播放器的问题；没有数字 = 压根没取到可播条目
    partial void OnCurrentChanged(VideoItem? value)
    {
        if (value is not null)
        {
            Status = Douyin.Feed.Session + " [" + (_index + 1) + "/" + _items.Count + "]";

            // 真播到这一条了：从"没看过"的垫底缓存里划掉，下次启动不再拿它填空当。
            if (_unplayed.Remove(value))
            {
                FeedUnplayedCache.Save(_unplayed);
                PrefetchUnplayedSprites();
            }
        }

        UpdateNext();
        UpdateProbe();
    }

    /// <summary>
    /// 垫底缓存里的条目也要有雪碧图：这些条目只被“取回”、没被播过，不会走舞台的进条预取，
    /// 所以在落盘后按 id 把它们整组雪碧图补进 video-cache/preview。后台顺序跑，失败静默。
    /// </summary>
    private void PrefetchUnplayedSprites()
    {
        if (_unplayed.Count == 0)
        {
            return;
        }

        SeekPreviewDiskCache.Prefetch(_unplayed
            .TakeLast(12)   // 与 FeedUnplayedCache 的 Cap 对齐：只补会在下次启动垫底的那批
            .Where(static v => v.PreviewSprite is not null)
            .Select(static v => (v.Id, v.PreviewSprite!)));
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

    private static VideoItem ItemOf(VideoCard card) => new(
        card.Id, card.Desc, card.Author, card.Play, card.Cover, card.CreateTime,
        card.SecUid, card.AuthorId, card.Avatar, card.Digg, card.Comment, card.Collect, card.Share, card.Width, card.Height,
        card.Qualities, card.Music, card.FriendRecommender, MusicId: card.MusicId, MusicCover: card.MusicCover,
        DurationMs: card.DurationMs, Liked: card.Liked,
        MixId: card.MixId, MixName: card.MixName, MixEpisode: card.MixEpisode, MixTotal: card.MixTotal,
        PreviewSprite: card.PreviewSprite, IsAd: card.IsAd);

    private async Task FetchPageAsync()
    {
        // 把最近看过的 id 交给服务端（presented_ids），让它别再回吐旧条目；_history 跨进程保留，重启也接得上
        var presented = new List<string>();
        for (int i = Math.Max(0, _history.Count - PresentedWindow); i < _history.Count; i++)
        {
            presented.Add(_history[i]);
        }

        IReadOnlyList<VideoCard> page = await Task.Run(() => Douyin.Feed.NextBurstAsync(presented, BurstFanout, CancellationToken.None));
        bool grew = false;
        foreach (VideoCard card in page)
        {
            // _seenIds.Add 返回 false 表示这条历史里已经推过——跳过，杜绝跨会话的重复条目
            if (card.Play.Length > 0 && _seenIds.Add(card.Id))
            {
                VideoItem item = ItemOf(card);
                _items.Add(item);
                _itemBytes += ItemBytesOf(item);
                _history.Add(card.Id);
                // 取回但还没播：进"没看过"缓存，供下次启动垫底。
                _unplayed.Add(item);
                grew = true;
            }
        }

        if (grew)
        {
            SaveHistory();
            FeedUnplayedCache.Save(_unplayed);
            PrefetchUnplayedSprites();
        }

        // 列表长了，原先"没有下一条"的可能就有了：预载跟着补上
        UpdateNext();
        Status = Douyin.Feed.Session;
        UpdateProbe();
    }

    private static long ItemBytesOf(VideoItem item) =>
        (long)(item.Id.Length + item.Desc.Length + item.Author.Length + item.PlayUrl.Length
            + item.CoverUrl.Length + item.SecUid.Length + item.AuthorId.Length + item.Avatar.Length
            + item.Music.Length + item.MusicCover.Length + item.MixId.Length + item.MixName.Length + 256) * 2;

    /// <summary>给组成探针报列表规模：长跑看托管侧是不是单纯把越来越长的流堆在内存里。</summary>
    private void UpdateProbe()
    {
        MemoryProbe.Set("feed.items", _items.Count);
        MemoryProbe.Set("feed.unplayed", _unplayed.Count);
        MemoryProbe.Set("feed.history", _history.Count);
        MemoryProbe.Set("feed.seen", _seenIds.Count);
        MemoryProbe.Set("feed.item_kb", _itemBytes / 1024);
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
