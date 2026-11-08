namespace WinDouYin.Memory;

/// <summary>
/// 内存分区。分区的意义只有一个：**可回收性不同**。
///
/// Linux 把内存分成 anon（没有 swap 就收不回）和 page cache（随时可丢，丢了再读盘），
/// 回收器据此决定先动谁。这里照同一刀切：
/// - <see cref="Block"/> / <see cref="Image"/> / <see cref="Encoded"/> / <see cref="Page"/> 是缓存类，
///   丢了还能从网络、磁盘或重新导航拿回来，属于"可回收"；
/// - <see cref="Stage"/> 和 <see cref="Managed"/> 是活着的运行时状态，收了就是掉帧或崩，属于 anon。
///
/// 缓存区之间也不是平等的：重建成本差一个数量级，所以每个回收者还带一个 Order（见
/// <see cref="IMemoryReclaimer.Order"/>），小的先走。
/// </summary>
public enum MemoryZone
{
    /// <summary>视频块缓存：MediaCache 的固定槽 + 磁盘缓存的待写队列。重建要重新走网络。</summary>
    Block = 0,

    /// <summary>解码后的位图（BGRA）。重建只要再解一次编码字节，最便宜的一档。</summary>
    Image = 1,

    /// <summary>图片的编码字节（JPEG/WebP 原样）。重建要重新下载，比位图贵。</summary>
    Encoded = 2,

    /// <summary>页面实例（Frame 的导航缓存）。重建 = 重新导航 + 重新取数，最贵的一档缓存。</summary>
    Page = 3,

    /// <summary>播放管线：MF 解码面、软解帧池。不可回收，只能靠"别开第二条"来省。</summary>
    Stage = 4,

    /// <summary>托管堆。只报不记（值由宿主动调 <c>ReportManaged</c> 送进来）。</summary>
    Managed = 5,
}

/// <summary>
/// 压力事件的来源。用来回答"卡在哪"，也是 PSI 口径的分子。
/// 只记时间，不记次数为主——Linux 的 PSI 也是按"损失了多少时间"算，不是按事件数。
/// </summary>
public enum MemoryStall
{
    /// <summary>等一个视频块（预取还没到手，解码线程在等）。</summary>
    Block = 0,

    /// <summary>等图片解码（窗口外的图还没解出来，翻页被挡了一下）。</summary>
    Image = 1,

    /// <summary>UI 线程迟到（定时器实际间隔明显超过约定期限）。</summary>
    Ui = 2,

    /// <summary>同步回收本身花掉的时间（direct reclaim 的代价）。</summary>
    Direct = 3,
}
