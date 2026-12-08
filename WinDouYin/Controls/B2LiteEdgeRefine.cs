#if !HAS_UNO
using System;

namespace WinDouYin.Controls;

/// <summary>
/// B2-Lite 最终矩形的边界精修：worker 额外给出 shadow 分辨率的逐行/逐列
/// “是否曾亮过”掩码。B2 的 row/col counts 不受影响，这里只把已经算出的
/// 矩形向内收到真正的黑/画面分界（用二分找 first/last true）。
/// </summary>
internal static class B2LiteEdgeRefine
{
    public static (uint X, uint Y, uint Width, uint Height)? Refine(
        uint x,
        uint y,
        uint width,
        uint height,
        byte[] rowBright,
        byte[] colBright,
        uint sourceWidth,
        uint sourceHeight)
    {
        if (rowBright.Length == 0 || colBright.Length == 0
            || sourceWidth == 0 || sourceHeight == 0)
        {
            return null;
        }

        int maskRows = rowBright.Length;
        int maskCols = colBright.Length;
        int left = (int)Math.Round(x * (double)maskCols / sourceWidth);
        int top = (int)Math.Round(y * (double)maskRows / sourceHeight);
        int right = (int)Math.Round((x + width) * (double)maskCols / sourceWidth);
        int bottom = (int)Math.Round((y + height) * (double)maskRows / sourceHeight);
        left = Math.Clamp(left, 0, maskCols);
        right = Math.Clamp(right, left, maskCols);
        top = Math.Clamp(top, 0, maskRows);
        bottom = Math.Clamp(bottom, top, maskRows);
        if (right <= left || bottom <= top)
        {
            return null;
        }

        int[] rowPrefix = Prefix(rowBright);
        int[] colPrefix = Prefix(colBright);
        int firstRow = FirstTrue(rowPrefix, top, bottom);
        int lastRow = LastTrue(rowPrefix, top, bottom);
        int firstCol = FirstTrue(colPrefix, left, right);
        int lastCol = LastTrue(colPrefix, left, right);
        if (firstRow < 0 || lastRow < firstRow || firstCol < 0 || lastCol < firstCol)
        {
            return null;
        }

        uint newX = (uint)Math.Floor(firstCol * (double)sourceWidth / maskCols);
        uint newY = (uint)Math.Floor(firstRow * (double)sourceHeight / maskRows);
        uint newRight = (uint)Math.Ceiling((lastCol + 1) * (double)sourceWidth / maskCols);
        uint newBottom = (uint)Math.Ceiling((lastRow + 1) * (double)sourceHeight / maskRows);
        // 540p shadow 与主视频是两条转码；实测纵向边界会整体偏上约 4px
        // （720x1288 源：shadow 边界 437，主视频实际画面从 441 开始）。
        // 这里只在原框内把精修后的纵向区间整体下移 4px，既去掉顶部残留
        // 黑边，也避免把底部内容多裁掉。
        const uint ShadowVerticalBias = 4;
        if (newBottom + ShadowVerticalBias <= y + height)
        {
            newY += ShadowVerticalBias;
            newBottom += ShadowVerticalBias;
        }
        // 掩码分辨率比源低，边界可能落到原框外 1~2px；只允许向内收敛，
        // 不允许借精修把框反向扩大（那会重新把黑边放回来）。
        newX = Math.Max(newX, x);
        newY = Math.Max(newY, y);
        newRight = Math.Min(newRight, x + width);
        newBottom = Math.Min(newBottom, y + height);
        if (newRight <= newX || newBottom <= newY)
        {
            return null;
        }

        // 只在“确实是向内收”时采用；四边任一边收超过 32px 就说明掩码
        // 可能把暗部内容判掉了，宁可保留 B2 原框。
        const uint MaxInset = 32;
        if (newX < x || newY < y || newRight > x + width || newBottom > y + height
            || newX - x > MaxInset || newY - y > MaxInset
            || x + width - newRight > MaxInset || y + height - newBottom > MaxInset)
        {
            return null;
        }

        uint newWidth = newRight - newX;
        uint newHeight = newBottom - newY;
        if (newWidth == width && newHeight == height && newX == x && newY == y)
        {
            return null;
        }
        return (newX, newY, newWidth, newHeight);
    }

    private static int[] Prefix(byte[] bits)
    {
        int[] prefix = new int[bits.Length + 1];
        for (int i = 0; i < bits.Length; i++)
        {
            prefix[i + 1] = prefix[i] + (bits[i] != 0 ? 1 : 0);
        }
        return prefix;
    }

    private static int FirstTrue(int[] prefix, int start, int end)
    {
        int lo = start;
        int hi = end;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (prefix[mid + 1] - prefix[start] > 0)
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }
        return lo < end && prefix[lo + 1] - prefix[start] > 0 ? lo : -1;
    }

    private static int LastTrue(int[] prefix, int start, int end)
    {
        int lo = start;
        int hi = end;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (prefix[end] - prefix[mid] > 0)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return lo >= start && prefix[end] - prefix[lo] > 0 ? lo : -1;
    }
}
#endif