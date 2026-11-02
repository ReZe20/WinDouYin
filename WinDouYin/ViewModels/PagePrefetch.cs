using WinDouYin.Contracts;

namespace WinDouYin.ViewModels;

/// <summary>
/// 页面预读取：设置页「页面」那一档里勾出来的清单，落到这里把第一页<b>提前备好</b>。
///
/// 口径（用户 2026-11-02 点名）：<b>程序启动显示的那一页不准备，其余勾着的才备</b>——那一页一进来就自己
/// 把数据取到手了，再从后台备一遍是白费；判据读的是设置里那枚「启动页面」(<c>AppSettings.StartupPage</c>)，
/// <b>不看用户后来翻到哪</b>：翻页不触发预读，也就不会在你正看着某一页时从背后打请求。
///
/// 只有真带着<b>进程内分类账</b>的三页能预读——精选 17 类、直播 9 类、短剧 21 类。
/// 推荐/关注/朋友那三页没有这样一本账（VM 长在页面实例上，离开就没了），AI 与设置更没东西可取，
/// 所以勾选树上不摆它们：摆一格没有落点可打的勾，比缺一格更糟。
///
/// 每一发都走那一页本来就在用的取数口，只写各自的账、不动用户正在看的那一页；出网那一发过取数层的
/// 同一把节拍闸（900ms），所以勾得再多也不会变成一场洪水，只是排队排得久一点。
///
/// 线程口径：取数与解码已经推到池线程（三页的取数 await 都包在 <c>Task.Run</c> 里），
/// 这里的编排留在 UI 线程——三本账的行集合是 <c>ObservableCollection</c>，落账那一跳必须在 UI 线程上动。
/// </summary>
public static class PagePrefetch
{
    /// <summary>精选「全部」这种本体不带 tag 的第一格，在键里写成 <c>all</c>。</summary>
    private const string AllLeaf = "all";

    private static IReadOnlyList<string>? _keyOrder;

    /// <summary>一轮在飞的记号，与"跑完之后还要再补一轮"的记号。</summary>
    private static int _running;
    private static int _again;

    /// <summary>
    /// 全部可预读的键，顺序固定为精选→直播→短剧、各自照分类表。落盘时按它排一遍，
    /// settings.json 里才不会每存一次换个序。只碰三张分类表，不解 resw——启动那一笔防抖保存
    /// 可能发生在主窗建起来之前，那会儿不能把资源装载器拽进来。
    /// </summary>
    public static IReadOnlyList<string> KeyOrder => _keyOrder ??= BuildKeyOrder();

    private static IReadOnlyList<string> BuildKeyOrder()
    {
        var keys = new List<string>();

        foreach (FeaturedCategory c in FeaturedViewModel.CategoryTable)
        {
            keys.Add("Featured/" + LeafOf(c.Tag));
        }

        foreach (LiveSection s in LiveViewModel.Shared.Sections)
        {
            keys.Add("Live/" + s.Tag);
        }

        foreach (SeriesCategory c in SeriesViewModel.CategoryTable)
        {
            keys.Add("Series/" + c.Tag);
        }

        return keys;
    }

    /// <summary>这一格上屏的名字：与各页页签上那几个字一字不差（精选/短剧是分类表里的常量，直播走 resw）。</summary>
    public static string LabelOf(string key)
    {
        if (!TrySplit(key, out string pageTag, out string leaf))
        {
            return key;
        }

        return pageTag switch
        {
            "Featured" => FeaturedViewModel.CategoryTable
                .FirstOrDefault(c => LeafOf(c.Tag) == leaf)?.Label ?? key,
            "Live" => LiveViewModel.Shared.Sections
                .FirstOrDefault(s => s.Tag == leaf)?.DisplayName ?? key,
            "Series" => SeriesViewModel.CategoryTable
                .FirstOrDefault(c => c.Tag == leaf)?.Label ?? key,
            _ => key,
        };
    }

    /// <summary>
    /// 排一轮预取：到点之后把设置里勾着的、且不是启动页的那些第一页取进各自那本账。
    /// 已经有一轮在跑就不再开第二轮，只留一个"跑完再补一轮"的记号——点「全选」会连着报十七次改动，
    /// 那只是一次表态，该并进同一轮里做完；把在飞的那轮取消掉反而永远排不完一批。
    /// </summary>
    public static void RunAfter(TimeSpan delay)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            Volatile.Write(ref _again, 1);
            return;
        }

        _ = RunCoreAsync(delay);
    }

    private static async Task RunCoreAsync(TimeSpan delay)
    {
        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay);
            }

            // 先抄一份：这一轮跑到一半用户又改了勾选，改动那一下会留下"补一轮"的记号
            foreach (string key in App.Settings.PrefetchKeys.ToArray())
            {
                try
                {
                    await WarmAsync(key);
                }
                catch (Exception ex)
                {
                    // 预取失败不打扰界面：真点到那一页时还会按需再取
                    MfLog.Write("app: 页面预取失败 " + key + " · " + ex.GetType().Name + " · " + ex.Message);
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }

        if (Interlocked.Exchange(ref _again, 0) == 1)
        {
            RunAfter(TimeSpan.FromMilliseconds(300));
        }
    }

    /// <summary>按键补一类的第一页。启动就显示的那一页整页跳过；已经取到过、正在取的也跳过。</summary>
    private static async Task WarmAsync(string key)
    {
        if (!TrySplit(key, out string pageTag, out string leaf))
        {
            return;
        }

        // 判据只看「启动显示哪一页」：那一页自己进场就会取，不必从后台再备一遍
        if (string.Equals(pageTag, App.Settings.StartupPage, StringComparison.Ordinal))
        {
            return;
        }

        switch (pageTag)
        {
            case "Featured":
            {
                // 精选没登录就是空的，别把「登录后才会出现精选内容」那句提示预推进账里
                if (!Douyin.Feed.IsLoggedIn)
                {
                    return;
                }

                FeaturedCategory? category = FeaturedViewModel.CategoryTable
                    .FirstOrDefault(c => string.Equals(LeafOf(c.Tag), leaf, StringComparison.Ordinal));
                if (category is not null)
                {
                    await FeaturedViewModel.Shared.WarmAsync(category);
                }

                return;
            }
            case "Live":
            {
                LiveSection? section = LiveViewModel.Shared.Sections
                    .FirstOrDefault(s => string.Equals(s.Tag, leaf, StringComparison.Ordinal));
                if (section is null)
                {
                    return;
                }

                LiveSectionState state = LiveViewModel.Shared.StateOf(section);
                if (state.LoadedOnce || state.IsBusy)
                {
                    return;
                }

                await state.LoadAsync(refresh: true);
                return;
            }
            case "Series":
            {
                SeriesCategory? category = SeriesViewModel.CategoryTable
                    .FirstOrDefault(c => string.Equals(c.Tag, leaf, StringComparison.Ordinal));
                if (category is null)
                {
                    return;
                }

                SeriesCategoryState state = SeriesViewModel.Shared.StateOf(category);
                if (state.LoadedOnce || state.IsBusy)
                {
                    return;
                }

                await state.LoadAsync(refresh: true);
                return;
            }
        }
    }

    /// <summary>把「页/分类」拆成两截；不成形的键（旧档、手改的 json）一律判为不可用。</summary>
    private static bool TrySplit(string key, out string pageTag, out string leaf)
    {
        pageTag = string.Empty;
        leaf = string.Empty;
        int slash = key.IndexOf('/');
        if (slash <= 0 || slash == key.Length - 1)
        {
            return false;
        }

        pageTag = key[..slash];
        leaf = key[(slash + 1)..];
        return true;
    }

    /// <summary>精选「全部」那格的本体是空 tag，键里给它一个写法。</summary>
    private static string LeafOf(string tag) => tag.Length > 0 ? tag : AllLeaf;
}
