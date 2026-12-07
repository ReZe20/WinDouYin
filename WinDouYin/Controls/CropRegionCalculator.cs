#if !HAS_UNO
using System;

namespace WinDouYin.Controls;

/// <summary>
/// Converts a final B2-Lite shadow activity into the same source-coordinate
/// rectangle that the Rust player computes. Used only by the host-side
/// precompute queue; the live player keeps the Rust implementation.
/// </summary>
internal static class CropRegionCalculator
{
    private const float RoiThresholdPct = 5.0f;
    private const byte LumaThreshold = 24;

    public static CropRegion? FromActivity(
        B2LiteShadowService.B2LiteActivity activity,
        string videoId)
    {
        if (videoId.Length == 0
            || activity.Width == 0
            || activity.Height == 0)
        {
            return null;
        }

        if (activity.FullFrame)
        {
            return new CropRegion(
                videoId,
                (int)activity.Width,
                (int)activity.Height,
                0u,
                0u,
                activity.Width,
                activity.Height,
                DateTimeOffset.Now,
                JsonCropRegionStore.CurrentAnalyzerVersion);
        }

        if (activity.Frames < 3)
        {
            return null;
        }

        int mbWidth = (int)((activity.Width + 15u) / 16u);
        int mbHeight = (int)((activity.Height + 15u) / 16u);
        if (mbWidth == 0 || mbHeight == 0
            || activity.ColumnCounts.Length != mbWidth
            || activity.RowCounts.Length != mbHeight)
        {
            return null;
        }

        int firstRow = -1;
        int lastRow = -1;
        for (int y = 0; y < mbHeight; y++)
        {
            if (IsActive(activity.RowCounts[y], activity.Frames * (ulong)mbWidth))
            {
                firstRow = firstRow < 0 ? y : firstRow;
                lastRow = y;
            }
        }
        int firstColumn = -1;
        int lastColumn = -1;
        for (int x = 0; x < mbWidth; x++)
        {
            if (IsActive(activity.ColumnCounts[x], activity.Frames * (ulong)mbHeight))
            {
                firstColumn = firstColumn < 0 ? x : firstColumn;
                lastColumn = x;
            }
        }
        if (firstRow < 0 || firstColumn < 0)
        {
            return null;
        }

        Box coarse = new(
            (uint)(firstColumn * 16),
            (uint)(firstRow * 16),
            Math.Min((uint)((lastColumn + 1) * 16), activity.Width)
                - (uint)(firstColumn * 16),
            Math.Min((uint)((lastRow + 1) * 16), activity.Height)
                - (uint)(firstRow * 16));

        Box tightened = coarse;
        if (activity.Luma is { Length: > 0 } luma
            && activity.LumaWidth > 0
            && activity.LumaHeight > 0
            && luma.Length >= activity.LumaWidth * activity.LumaHeight)
        {
            Box? lumaBox = DetectLumaBox(luma, activity.LumaWidth, activity.LumaHeight);
            if (lumaBox is { } box)
            {
                Box mapped = ScaleLumaBox(box, activity.LumaWidth, activity.LumaHeight,
                    activity.Width, activity.Height);
                tightened = Union(coarse, mapped);
            }
        }

        if (activity.RowBright is { Length: > 0 } rowBright
            && activity.ColBright is { Length: > 0 } colBright)
        {
            var refined = B2LiteEdgeRefine.Refine(
                tightened.X, tightened.Y, tightened.Width, tightened.Height,
                rowBright, colBright, activity.Width, activity.Height);
            if (refined is { } r)
            {
                tightened = new Box(r.X, r.Y, r.Width, r.Height);
            }
        }

        if (tightened.Width == 0 || tightened.Height == 0)
        {
            return null;
        }
        return new CropRegion(
            videoId,
            (int)activity.Width,
            (int)activity.Height,
            tightened.X,
            tightened.Y,
            tightened.Width,
            tightened.Height,
            DateTimeOffset.Now,
            JsonCropRegionStore.CurrentAnalyzerVersion);
    }

    private static bool IsActive(ulong count, ulong denominator)
    {
        return denominator != 0
            && count * 100.0 / denominator >= RoiThresholdPct;
    }

    private static Box? DetectLumaBox(byte[] luma, uint width, uint height)
    {
        int top = 0;
        while (top < height && RowDark(luma, width, top))
        {
            top++;
        }
        int bottom = (int)height;
        while (bottom > top && RowDark(luma, width, bottom - 1))
        {
            bottom--;
        }
        int left = 0;
        while (left < width && ColumnDark(luma, width, height, left))
        {
            left++;
        }
        int right = (int)width;
        while (right > left && ColumnDark(luma, width, height, right - 1))
        {
            right--;
        }
        if (right <= left || bottom <= top)
        {
            return null;
        }
        return new Box((uint)left, (uint)top,
            (uint)(right - left), (uint)(bottom - top));
    }

    private static bool RowDark(byte[] luma, uint width, int y)
    {
        int offset = y * (int)width;
        for (int x = 0; x < (int)width; x++)
        {
            if (luma[offset + x] > LumaThreshold)
            {
                return false;
            }
        }
        return true;
    }

    private static bool ColumnDark(byte[] luma, uint width, uint height, int x)
    {
        for (int y = 0; y < (int)height; y++)
        {
            if (luma[y * (int)width + x] > LumaThreshold)
            {
                return false;
            }
        }
        return true;
    }

    private static Box ScaleLumaBox(Box box, uint lumaWidth, uint lumaHeight,
        uint sourceWidth, uint sourceHeight)
    {
        double sx = sourceWidth / (double)lumaWidth;
        double sy = sourceHeight / (double)lumaHeight;
        uint x = (uint)Math.Round(box.X * sx);
        uint y = (uint)Math.Round(box.Y * sy);
        uint width = (uint)Math.Ceiling(box.Width * sx);
        uint height = (uint)Math.Ceiling(box.Height * sy);
        width = Math.Min(width, sourceWidth - Math.Min(x, sourceWidth));
        height = Math.Min(height, sourceHeight - Math.Min(y, sourceHeight));
        return new Box(x, y, width, height);
    }

    private static Box Union(Box a, Box b)
    {
        uint x = Math.Min(a.X, b.X);
        uint y = Math.Min(a.Y, b.Y);
        uint right = Math.Max(a.X + a.Width, b.X + b.Width);
        uint bottom = Math.Max(a.Y + a.Height, b.Y + b.Height);
        return new Box(x, y, right - x, bottom - y);
    }

    private readonly record struct Box(uint X, uint Y, uint Width, uint Height);
}
#endif
