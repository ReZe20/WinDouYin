namespace WinDouYin.Contracts;

/// <summary>
/// 取数层的挂载点。实现住在取数后端插件（只碰抖音服务器的那层），由插件宿主
/// （<c>WinDouYin.Plugin</c> 的 <c>DouyinBoot.Attach()</c>）启动挂一次；界面侧从头到尾只认
/// <see cref="IDouyinFeed"/> 与同目录的开源类型，编译期碰不到任何报文形状。
/// </summary>
public static class Douyin
{
    private static IDouyinFeed? _feed;

    /// <summary>取数门面。没挂上就直接炸，别静默给一套假数据。</summary>
    public static IDouyinFeed Feed => _feed ?? throw new InvalidOperationException(
        "取数层还没挂上：App 启动里要先调一次 Douyin.Attach(...)。");

    public static bool Attached => _feed is not null;

    /// <summary>
    /// 热切换：门面被换成另一枚实现（旧的后端插件→新的/空实现）之后抬一次。
    /// 订阅方据此把事件重新挂到新门面上、清掉旧状态的引用。第一次挂载不抬。
    /// 抬的时候 <see cref="Feed"/> 已经是新实现。
    /// </summary>
    public static event Action? FeedChanged;

    public static void Attach(IDouyinFeed feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        IDouyinFeed? previous = Interlocked.Exchange(ref _feed, feed);
        if (previous is null || ReferenceEquals(previous, feed))
        {
            return;
        }

        // 热切换通知：逐个调、单个订阅方抛异常不挡别的订阅方与切换本身。
        Action? handlers = FeedChanged;
        if (handlers is null)
        {
            return;
        }

        foreach (Action handler in handlers.GetInvocationList())
        {
            try
            {
                handler();
            }
            catch
            {
                // 订阅方自己的问题，不改变“门面已换”的事实
            }
        }
    }
}
