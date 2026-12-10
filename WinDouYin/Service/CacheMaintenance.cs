namespace WinDouYin.Service;

/// <summary>
/// 启动时的缓存维护：把几种「有预算/TTL、但从没人回收」的落盘缓存收一遍。
/// 放在 App.OnLaunched 的线程池上跑，早于任何播放器/WebView2；失败只记日志。
/// </summary>
public static class CacheMaintenance
{
    public static void RunOnStartup()
    {
        // 启动头几拍 mf.log 还没被播放页 Open 过，先开一下，清扫结果才落得进日志
        MfLog.Open();

        // 悬停预览雪碧图：迁出 video-cache + 按 64MB 预算裁一次
        SeekPreviewDiskCache.SweepOnStartup();

        // 评论/弹幕落盘：只留 15 分钟 TTL 内的文件
        CommentDiskCache.SweepExpired();
        DanmakuDiskCache.SweepExpired();
    }
}
