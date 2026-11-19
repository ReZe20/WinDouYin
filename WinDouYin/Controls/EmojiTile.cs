using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Contracts;

namespace WinDouYin.Controls;

/// <summary>
/// 表情面板的一格。只保存原始表情项，图片源等真正需要显示时才建：
/// ItemsRepeater 虚拟化后，视口外那些格子不会碰 BitmapImage。
/// </summary>
public sealed class EmojiTile
{
    /// <summary>
    /// 面板里只画 24×24（高分屏按 2 倍留量）。官方表情原图可能是几百像素，
    /// 不设 DecodePixelWidth 时 BitmapImage 会按原尺寸解码，214 枚一起铺开会直接
    /// 把托管/非托管内存和 GC 拉爆。
    /// </summary>
    private const int DecodePixelWidth = 48;

    // 同一个 URL 的 ImageSource 只建一份：ItemsRepeater 划动会反复 prepare/recycle，
    // 每次 new BitmapImage 都会重新走一遍图片管线，GC 就是这么堆起来的。
    private static readonly Dictionary<string, ImageSource> Images = new(StringComparer.Ordinal);
    private static readonly Queue<string> ImageOrder = new();
    private const int MaxCachedImages = 512;

    private readonly string _imageUrl;

    public EmojiTile(EmojiItem item)
    {
        Item = item;
        _imageUrl = item.ImageUrl;
    }

    public EmojiItem Item { get; }

    public string Code => Item.Code;

    public ImageSource Image
    {
        get
        {
            if (Images.TryGetValue(_imageUrl, out ImageSource? image))
            {
                return image;
            }

            var created = new BitmapImage { DecodePixelWidth = DecodePixelWidth };
            created.UriSource = new Uri(_imageUrl);
            Images[_imageUrl] = created;
            ImageOrder.Enqueue(_imageUrl);

            // 表情表网络刷新时签名地址会换；老条目不能无限挂着，
            // 512 条（214 枚当前表情的两倍多）足够，超了按最早插入的淘汰。
            while (Images.Count > MaxCachedImages && ImageOrder.Count > 0)
            {
                Images.Remove(ImageOrder.Dequeue());
            }

            return created;
        }
    }
}
