using Windows.Media.Core;

namespace WinDouYin;

/// <summary>
/// 播放源的收口。Windows 上 <see cref="MediaSource"/> 是 IClosable，不 Dispose 就一直占着一套播放管线；
/// Uno 的 Skia 档根本没有这枚成员（运行时程序集里只剩一条记日志的空转桩，元数据实测），
/// 那一档把源交回 GC——临时文件该删还是照删，删文件的账在调用方。
/// </summary>
internal static class MediaSources
{
    public static void Release(MediaSource? source)
    {
#if !HAS_UNO
        source?.Dispose();
#endif
    }
}
