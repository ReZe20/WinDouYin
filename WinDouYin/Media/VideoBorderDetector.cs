using System;
using System.Collections.Generic;

namespace WinDouYin;

/// <summary>探测帧的像素排列：Mpv 的 SW 出帧是 bgr0，Windows ANGLE 的 glReadPixels 是 RGBA。</summary>
public enum VideoProbePixelFormat
{
    Bgra,
    Rgba,
}

/// <summary>视频文件里真正有画面的矩形（源视频像素坐标）。</summary>
public readonly record struct VideoCrop(int X, int Y, int Width, int Height)
{
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public override string ToString() => $"{Width}x{Height}+{X}+{Y}";
}

/// <summary>按画面比例保存的裁剪矩形，换清晰度时可按新分辨率重算。</summary>
public readonly record struct VideoCropRatio(double Left, double Top, double Right, double Bottom)
{
    public static VideoCropRatio FromCrop(VideoCrop crop, int sourceWidth, int sourceHeight)
    {
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return default;
        }

        return new VideoCropRatio(
            (double)crop.X / sourceWidth,
            (double)crop.Y / sourceHeight,
            (double)(sourceWidth - crop.X - crop.Width) / sourceWidth,
            (double)(sourceHeight - crop.Y - crop.Height) / sourceHeight);
    }

    public VideoCrop ToCrop(int sourceWidth, int sourceHeight)
    {
        int left = Math.Clamp((int)Math.Round(Left * sourceWidth), 0, Math.Max(0, sourceWidth - 2));
        int top = Math.Clamp((int)Math.Round(Top * sourceHeight), 0, Math.Max(0, sourceHeight - 2));
        int right = Math.Clamp((int)Math.Round(Right * sourceWidth), 0, Math.Max(0, sourceWidth - left - 2));
        int bottom = Math.Clamp((int)Math.Round(Bottom * sourceHeight), 0, Math.Max(0, sourceHeight - top - 2));
        return new VideoCrop(left, top, Math.Max(2, sourceWidth - left - right), Math.Max(2, sourceHeight - top - bottom));
    }
}

/// <summary>一帧小尺寸探测图。Pixels 按行优先、每行 Stride 字节。</summary>
public sealed record VideoProbeFrame(
    int Width,
    int Height,
    int Stride,
    byte[] Pixels,
    VideoProbePixelFormat Format,
    int SourceWidth,
    int SourceHeight,
    long Generation = 0);

/// <summary>单帧从四边扫出来的黑边宽度（探测图像素）。</summary>
public readonly record struct VideoFrameBorder(int Left, int Top, int Right, int Bottom)
{
    public override string ToString() => $"L{Left} T{Top} R{Right} B{Bottom}";
}

public enum VideoBorderStatus
{
    /// <summary>样本还不够，继续喂帧。</summary>
    Pending,

    /// <summary>没有检测到文件内置黑边。</summary>
    NoBars,

    /// <summary>检测到可裁的黑边。</summary>
    Cropped,

    /// <summary>样本看起来是误判（例如结果太小），不做裁剪。</summary>
    Rejected,
}

public readonly record struct VideoBorderDecision(
    VideoBorderStatus Status,
    VideoCrop? Crop,
    int Samples,
    string Reason);

/// <summary>
/// 视频内置黑边检测器（纯算法，不依赖 mpv/UI）。
///
/// 算法参考 FFmpeg cropdetect / Frame Player 的公开说明：
///   · 一行/列里超过 98% 的采样点亮度 ≤ <see cref="DefaultBlackLevel"/> 才算黑线；
///   · 从四边向里扫，全黑帧直接跳过；
///   · 至少 3 帧有效样本再投票；每条边允许一帧离群，取稳定样本里最窄的黑边；
///   · 每边不到画面 1% 不裁；裁后宽/高不足 30% 判误判；
///   · 四边同时缩进且不是 4:3/16:9/2.39 标准画幅时，按黑场/标题卡忽略。
/// 这样暗场景只会把黑边报大，取最窄值不会多裁；黑边里的字幕/小台标最多影响一帧。
/// </summary>
public sealed class VideoBorderDetector
{
    public const int DefaultBlackLevel = 24;

    private readonly List<Sample> _samples = [];
    private VideoBorderDecision? _decision;

    public int BlackLevel { get; init; } = DefaultBlackLevel;

    /// <summary>至少收集这么多有效帧才给结论。</summary>
    public int MinSamples { get; init; } = 3;

    /// <summary>优先收集这么多帧再落结论；中途有效帧不足时由调用方 Finalize() 用现有样本收口。</summary>
    public int PreferredSamples { get; init; } = 8;

    /// <summary>达到这么多帧仍无结论时给出 Rejected，避免无限探测。</summary>
    public int MaxSamples { get; init; } = 12;

    public int SampleCount => _samples.Count;

    public bool HasDecision => _decision is not null;

    public VideoBorderDecision? Decision => _decision;

    public void Reset()
    {
        _samples.Clear();
        _decision = null;
    }

    /// <summary>喂一帧；返回 null 表示还不到结论，返回带 Pending 的 decision 也继续喂。</summary>
    public VideoBorderDecision? Accept(VideoProbeFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        if (_decision is { } decided)
        {
            return decided;
        }

        if (frame.Width <= 0 || frame.Height <= 0 || frame.SourceWidth <= 0 || frame.SourceHeight <= 0
            || frame.Stride < frame.Width * 4 || frame.Pixels.Length < frame.Stride * frame.Height)
        {
            return null;
        }

        VideoFrameBorder border = AnalyzeFrame(
            frame.Pixels, frame.Width, frame.Height, frame.Stride, frame.Format, BlackLevel);

        // 整帧全黑（片头黑场/淡入淡出）不能作为样本：它的“黑边”会覆盖整张图。
        if (border.Left + border.Right >= frame.Width - 2 || border.Top + border.Bottom >= frame.Height - 2)
        {
            return null;
        }

        _samples.Add(new Sample(border, frame.Width, frame.Height, frame.SourceWidth, frame.SourceHeight));

        if (_samples.Count < MinSamples)
        {
            return new VideoBorderDecision(VideoBorderStatus.Pending, null, _samples.Count, "样本不足");
        }

        if (_samples.Count < PreferredSamples && _samples.Count < MaxSamples)
        {
            return new VideoBorderDecision(VideoBorderStatus.Pending, null, _samples.Count, "继续采样");
        }

        return Finalize();
    }

    /// <summary>
    /// 采样窗口结束时用现有有效样本收口。片头黑场会吞掉几帧，不能因为没凑满
    /// <see cref="PreferredSamples"/> 就把已有结论作废；只要达到 <see cref="MinSamples"/> 就判。
    /// </summary>
    public VideoBorderDecision Finalize()
    {
        if (_decision is { } decided)
        {
            return decided;
        }

        if (_samples.Count < MinSamples)
        {
            return new VideoBorderDecision(VideoBorderStatus.Pending, null, _samples.Count, "有效帧不足");
        }

        VideoBorderDecision result = Decide();
        _decision = result;
        return result;
    }

    /// <summary>只分析一帧，返回四边黑边宽度；全黑帧会返回四条边都很大。</summary>
    public static VideoFrameBorder AnalyzeFrame(
        byte[] pixels,
        int width,
        int height,
        int stride,
        VideoProbePixelFormat format,
        int blackLevel = DefaultBlackLevel)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (width <= 0 || height <= 0 || stride < width * 4 || pixels.Length < stride * height)
        {
            return new VideoFrameBorder(0, 0, 0, 0);
        }

        int top = 0;
        while (top < height && IsRowBlack(pixels, width, height, stride, format, top, blackLevel))
        {
            top++;
        }
        // 黑边与内容之间常有一条压缩/缩放过渡行：均值已很暗，但整行仍有
        // 少量像素高于 blackLevel（实测约 40–55% 亮点）。严格 98% 黑线会把它
        // 漏在裁剪区里，表现为底部 1–3px 灰黑边；这里只额外吸收紧邻的一行。
        if (top < height && IsTransitionRow(pixels, width, height, stride, format, top, blackLevel))
        {
            top++;
        }

        int bottom = 0;
        while (bottom < height - top && IsRowBlack(pixels, width, height, stride, format, height - 1 - bottom, blackLevel))
        {
            bottom++;
        }
        if (bottom < height - top && IsTransitionRow(pixels, width, height, stride, format, height - 1 - bottom, blackLevel))
        {
            bottom++;
        }

        int left = 0;
        while (left < width && IsColumnBlack(pixels, width, height, stride, format, left, blackLevel))
        {
            left++;
        }
        if (left < width && IsTransitionColumn(pixels, width, height, stride, format, left, blackLevel))
        {
            left++;
        }

        int right = 0;
        while (right < width - left && IsColumnBlack(pixels, width, height, stride, format, width - 1 - right, blackLevel))
        {
            right++;
        }
        if (right < width - left && IsTransitionColumn(pixels, width, height, stride, format, width - 1 - right, blackLevel))
        {
            right++;
        }

        return new VideoFrameBorder(left, top, right, bottom);
    }

    private VideoBorderDecision Decide()
    {
        Sample first = _samples[0];

        int left = PickEdge(_samples.ConvertAll(s => s.Border.Left), first.ProbeWidth);
        int top = PickEdge(_samples.ConvertAll(s => s.Border.Top), first.ProbeHeight);
        int right = PickEdge(_samples.ConvertAll(s => s.Border.Right), first.ProbeWidth);
        int bottom = PickEdge(_samples.ConvertAll(s => s.Border.Bottom), first.ProbeHeight);

        double scaleX = (double)first.SourceWidth / first.ProbeWidth;
        double scaleY = (double)first.SourceHeight / first.ProbeHeight;

        int leftPx = RoundEven(left * scaleX);
        int topPx = RoundEven(top * scaleY);
        int rightPx = RoundEven(right * scaleX);
        int bottomPx = RoundEven(bottom * scaleY);

        // 小于画面 1% 的黑边通常是编码器对齐填充，裁掉只会改变窗口形状。
        int minEdgeX = Math.Max(2, first.SourceWidth / 100);
        int minEdgeY = Math.Max(2, first.SourceHeight / 100);
        if (leftPx < minEdgeX) leftPx = 0;
        if (rightPx < minEdgeX) rightPx = 0;
        if (topPx < minEdgeY) topPx = 0;
        if (bottomPx < minEdgeY) bottomPx = 0;

        // 竖屏/横屏黑边本来是对称的；低分辨率探针在压缩过渡行上会有一两像素
        // 的一侧偏差（实测 1440x2574 给 882/880）。两侧都有黑边且差在 2% 内时
        // 取较大值对齐，避免较小的一侧把过渡行留在画面里。
        int symmetryX = Math.Max(2, first.SourceWidth / 50);
        int symmetryY = Math.Max(2, first.SourceHeight / 50);
        if (leftPx > 0 && rightPx > 0 && Math.Abs(leftPx - rightPx) <= symmetryX)
        {
            int symmetric = Math.Max(leftPx, rightPx);
            leftPx = rightPx = symmetric;
        }

        if (topPx > 0 && bottomPx > 0 && Math.Abs(topPx - bottomPx) <= symmetryY)
        {
            int symmetric = Math.Max(topPx, bottomPx);
            topPx = bottomPx = symmetric;
        }

        // VSR 会先把整帧（含黑边）做驱动级放大，放大后的黑区常带一点噪声/纹理；
        // 单边扫描会把靠近底部那几十行误判成“还有画面”（实测 576x1030 的上下
        // 黑边视频只报出 Top=352、Bottom=33，裁完仍留下半屏黑）。这类上下黑边
        // 片源通常是对称的：一边很大、另一边不到三分之一，且按大边对称后正好
        // 是标准画幅时，把两边对齐。
        int contentWidth = first.SourceWidth - leftPx - rightPx;
        if (topPx > minEdgeY && bottomPx < topPx / 3)
        {
            int symmetricHeight = first.SourceHeight - topPx * 2;
            if (symmetricHeight > 0 && IsStandardAspect(contentWidth, symmetricHeight))
            {
                bottomPx = topPx;
            }
        }
        else if (bottomPx > minEdgeY && topPx < bottomPx / 3)
        {
            int symmetricHeight = first.SourceHeight - bottomPx * 2;
            if (symmetricHeight > 0 && IsStandardAspect(contentWidth, symmetricHeight))
            {
                topPx = bottomPx;
            }
        }

        int cropW = first.SourceWidth - leftPx - rightPx;
        int cropH = first.SourceHeight - topPx - bottomPx;

        // 竖屏/横屏视频末尾仍可能跟着一条暗过渡行（1440p 档实测底部
        // 1691 行均值约 42、1692 行才全黑）；上下都有黑边时再多收 1px，
        // 把它排除掉，否则即使尺寸是 16:9，画面底部仍会露一线灰黑。
        if (topPx > 0 && bottomPx > 0 && cropH > 2)
        {
            cropH--;
        }
        if (leftPx > 0 && topPx > 0 && rightPx > 0 && bottomPx > 0
            && !IsStandardAspect(cropW, cropH))
        {
            return new VideoBorderDecision(
                VideoBorderStatus.Rejected, null, _samples.Count, "四边同时缩进且非标准画幅，按黑场/标题卡忽略");
        }

        if (cropW < Math.Max(2, first.SourceWidth * 0.30) || cropH < Math.Max(2, first.SourceHeight * 0.30))
        {
            return new VideoBorderDecision(
                VideoBorderStatus.Rejected, null, _samples.Count, "裁剪后画面不足原尺寸的 30%");
        }

        if (leftPx == 0 && topPx == 0 && rightPx == 0 && bottomPx == 0)
        {
            return new VideoBorderDecision(
                VideoBorderStatus.NoBars, null, _samples.Count, "未发现内置黑边");
        }

        return new VideoBorderDecision(
            VideoBorderStatus.Cropped,
            new VideoCrop(leftPx, topPx, cropW, cropH),
            _samples.Count,
            "检测到黑边");
    }

    /// <summary>
    /// 每条边取“稳定样本里最窄的黑边”。允许一帧离群：暗场景报得偏大、黑边里的字幕报得偏小，
    /// 只丢掉偏离中位数最远的一帧，剩下的取最窄值。两帧都报 0 时说明画面真的碰到边，不裁。
    /// </summary>
    private static int PickEdge(List<int> values, int dimension)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = new List<int>(values);
        sorted.Sort();
        int median = sorted[sorted.Count / 2];
        int tolerance = Math.Max(1, dimension / 100);

        int remove = -1;
        int maxDistance = -1;
        if (values.Count >= 3)
        {
            for (int i = 0; i < values.Count; i++)
            {
                int distance = Math.Abs(values[i] - median);
                if (distance > maxDistance)
                {
                    maxDistance = distance;
                    remove = i;
                }
            }
        }

        int best = int.MaxValue;
        for (int i = 0; i < values.Count; i++)
        {
            if (i == remove && maxDistance > tolerance)
            {
                continue;
            }

            best = Math.Min(best, values[i]);
        }

        return best == int.MaxValue ? median : best;
    }

    private static int RoundEven(double value) =>
        Math.Max(0, (int)Math.Round(value, MidpointRounding.AwayFromZero) & ~1);

    private static bool IsStandardAspect(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        double aspect = (double)width / height;
        return Math.Abs(aspect - (4.0 / 3.0)) < 0.03
            || Math.Abs(aspect - (16.0 / 9.0)) < 0.03
            || Math.Abs(aspect - 2.39) < 0.03;
    }

    private static bool IsRowBlack(
        byte[] pixels, int width, int height, int stride, VideoProbePixelFormat format, int y, int blackLevel)
    {
        int step = Math.Max(1, width / 96);
        int bright = 0;
        int total = 0;
        int row = y * stride;
        for (int x = 0; x < width; x += step)
        {
            total++;
            if (Luma(pixels, row + x * 4, format) > blackLevel)
            {
                bright++;
            }
        }

        // 98%（最多 1/50 采样点）偏亮就算黑线；阈值按样本数向下取整，最多放过 1 个亮点。
        return total > 0 && bright <= Math.Max(1, total / 50);
    }

    /// <summary>
    /// 过渡行/列：黑边与画面之间的压缩、缩放混合边。它不是纯黑（实测
    /// 约 40–55% 采样点略高于 blackLevel），但整体亮度仍很低，必须跟着
    /// 黑边一起裁掉，否则会留下 1–3px 灰黑线。只用于紧邻严格黑区的一行/列。
    /// </summary>
    private static bool IsTransitionRow(
        byte[] pixels, int width, int height, int stride, VideoProbePixelFormat format, int y, int blackLevel)
    {
        int step = Math.Max(1, width / 96);
        int bright = 0;
        int total = 0;
        int row = y * stride;
        for (int x = 0; x < width; x += step)
        {
            total++;
            if (Luma(pixels, row + x * 4, format) > blackLevel)
            {
                bright++;
            }
        }

        return total > 0 && bright * 100 <= total * 60;
    }

    private static bool IsColumnBlack(
        byte[] pixels, int width, int height, int stride, VideoProbePixelFormat format, int x, int blackLevel)
    {
        int step = Math.Max(1, height / 96);
        int bright = 0;
        int total = 0;
        int column = x * 4;
        for (int y = 0; y < height; y += step)
        {
            total++;
            if (Luma(pixels, y * stride + column, format) > blackLevel)
            {
                bright++;
            }
        }

        return total > 0 && bright <= Math.Max(1, total / 50);
    }

    private static bool IsTransitionColumn(
        byte[] pixels, int width, int height, int stride, VideoProbePixelFormat format, int x, int blackLevel)
    {
        int step = Math.Max(1, height / 96);
        int bright = 0;
        int total = 0;
        int column = x * 4;
        for (int y = 0; y < height; y += step)
        {
            total++;
            if (Luma(pixels, y * stride + column, format) > blackLevel)
            {
                bright++;
            }
        }

        return total > 0 && bright * 100 <= total * 60;
    }

    private static int Luma(byte[] pixels, int offset, VideoProbePixelFormat format)
    {
        byte b = format == VideoProbePixelFormat.Bgra ? pixels[offset] : pixels[offset + 2];
        byte g = pixels[offset + 1];
        byte r = format == VideoProbePixelFormat.Bgra ? pixels[offset + 2] : pixels[offset];
        return (r * 299 + g * 587 + b * 114) / 1000;
    }

    private readonly record struct Sample(
        VideoFrameBorder Border,
        int ProbeWidth,
        int ProbeHeight,
        int SourceWidth,
        int SourceHeight);
}
