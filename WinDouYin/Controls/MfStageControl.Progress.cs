using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using SkiaSharp.Views.Windows;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using WinDouYin.Memory;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinDouYin.Contracts;
using WinDouYin.Service;
using WinRT.Interop;

namespace WinDouYin.Controls;

public sealed partial class MfStageControl
{
    // ===== 进度条拖拽 =====

    private void OnProgressPressed(object sender, PointerRoutedEventArgs e) => _scrubbing = true;

    private void OnProgressReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_scrubbing)
        {
            SeekToSlider();
        }

        // 按住的指针可能被拖到条外：松手时按真实坐标判要不要留卡片，不认 capture 期间的旧标记
        Point p = e.GetCurrentPoint(ProgressSlider).Position;
        bool inside = ProgressSlider is not null
            && p.X >= 0 && p.X <= ProgressSlider.ActualWidth
            && p.Y >= -2 && p.Y <= ProgressSlider.ActualHeight + 2;
        _progressHover = inside;
        _progressHoverX = p.X;

        if (inside && _previewSpriteReady)
        {
            CancelSeekPreviewHide();
            ShowSeekPreview(ProgressSlider!.Value, p.X);
        }
        else
        {
            ScheduleHideSeekPreview();
        }
    }

    private void OnProgressCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_scrubbing)
        {
            SeekToSlider();
        }

        // capture 丢了（点空白、Thumb 交接）不代表指针离开条：还在条上就留着，离开才延时收
        if (!_progressHover)
        {
            ScheduleHideSeekPreview();
        }
    }

    // ===== 进度条帧预览（官方 video.big_thumbs 雪碧图）=====

    private static void OnPreviewSpriteChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => (d as MfStageControl)?.PrefetchSeekPreview();

    private void OnProgressPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _progressHover = true;
        CancelSeekPreviewHide();
        ProbeLog("pointer entered");
    }

    private void OnProgressPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        _progressHover = true;
        CancelSeekPreviewHide();
        Point p = e.GetCurrentPoint(ProgressSlider).Position;
        _progressHoverX = p.X;

#if !HAS_UNO
        if (_scrubbing && !_standby && !_tornDown && NativeStageBackend.Enabled &&
            App.Settings?.HighPerformancePlayback == true && _playing.Length > 0)
        {
            PlaybackCachePrefetch.Scrub(new PlaybackCacheSpec(
                ItemId ?? string.Empty, QualityKey ?? string.Empty, _playing, 3, 0,
                ProgressSlider.Value, _player.PlaybackSession.NaturalDuration.TotalSeconds));
        }
#endif

        if (!_previewSpriteReady || _previewSpriteInfo is null)
        {
            return;
        }

        // 拖动中 Value 就是落点（Thumb 有偏移，别再拿 x 反算）；悬停才按轨道宽度折算时间。
        ShowSeekPreview(_scrubbing ? ProgressSlider.Value : TimeAtProgressX(p.X), p.X);
    }

    private void OnProgressPointerExited(object sender, PointerRoutedEventArgs e)
    {
        ProbeLog("pointer exited");
        _progressHover = false;
        if (!_scrubbing)
        {
            ScheduleHideSeekPreview();
        }
    }

    /// <summary>悬停位置 → 秒数；两侧各留半个 Thumb（默认 20）的余量，免得边缘差一格。</summary>
    private double TimeAtProgressX(double x)
    {
        if (ProgressSlider is null)
        {
            return 0;
        }

        const double pad = 10;
        double width = ProgressSlider.ActualWidth - pad * 2;
        double max = ProgressSlider.Maximum > 1
            ? ProgressSlider.Maximum
            : (_previewSpriteInfo?.DurationMs ?? 0) / 1000.0;
        if (width <= 1 || max <= 0)
        {
            return 0;
        }

        double fraction = Math.Clamp((x - pad) / width, 0, 1);
        return ProgressSlider.Minimum + fraction * (max - ProgressSlider.Minimum);
    }

    private void ShowSeekPreview(double seconds, double pointerX)
    {
        if (_tornDown || SeekPreviewCard is null || ProgressSlider is null || !_previewSpriteReady
            || _previewSpriteInfo is null || _previewSheets is null
            || ProgressSlider.Visibility != Visibility.Visible)
        {
            return;
        }

        SeekPreview info = _previewSpriteInfo;
        int index = (int)Math.Floor(seconds / Math.Max(0.001, info.IntervalMs / 1000.0));
        index = Math.Clamp(index, 0, Math.Max(0, info.Frames - 1));
        int perSheet = Math.Max(1, info.Cols * info.Rows);
        int sheet = index / perSheet;
        int cell = index % perSheet;
        int col = cell % Math.Max(1, info.Cols);
        int row = cell / Math.Max(1, info.Cols);

        _previewRequestedSheet = sheet;
        _previewPaintCol = col;
        _previewPaintRow = row;
        EnsurePreviewSheetBitmap(sheet);

        if (_previewDrawnSheet != sheet || _previewDrawnCol != col || _previewDrawnRow != row)
        {
            _previewDrawnSheet = sheet;
            _previewDrawnCol = col;
            _previewDrawnRow = row;
            SeekPreviewCanvas?.Invalidate();
        }

        int wholeSecond = (int)Math.Floor(seconds);
        if (wholeSecond != _lastPreviewSecond)
        {
            _lastPreviewSecond = wholeSecond;
            SeekPreviewTime.Text = FormatTime(wholeSecond);
        }

        // 卡片底边压在进度条上方，水平跟指针、夹在舞台内（宽高按这一格的原始比例）
        Point origin = ProgressSlider.TransformToVisual(Root).TransformPoint(new Point(0, 0));
        double cardW = _previewCardW;
        double cardH = _previewCardH;
        double x = Math.Clamp(origin.X + pointerX - cardW / 2, 8, Math.Max(8, Root.ActualWidth - cardW - 8));
        double y = Math.Max(8, origin.Y - cardH - 6);
        SeekPreviewMove.X = x;
        SeekPreviewMove.Y = y;

        CancelSeekPreviewHide();
        SeekPreviewCard.Visibility = Visibility.Visible;
        if (SeekPreviewCard.ActualWidth <= 0)
        {
            SeekPreviewCard.UpdateLayout();   // 第一次显形时先把卡片实际宽高量出来，别让首帧空着
        }

        ProbeVisual("show");
    }

    /// <summary>当前要的第 N 张雪碧图已经解过就切过去；没解过就丢给线程池（一张只解一次）。</summary>
    private void EnsurePreviewSheetBitmap(int sheet)
    {
        if (_previewSheetBitmaps.TryGetValue(sheet, out SKBitmap? cached))
        {
            if (!ReferenceEquals(_previewPaintSheet, cached))
            {
                _previewPaintSheet = cached;
                _previewPaintSheetIndex = sheet;
            }

            return;
        }

        if (!_previewSheetLoading.Add(sheet))
        {
            return;   // 这一张已经在解
        }

        _ = Task.Run(() => DecodeSheetBitmapAsync(sheet));
    }

    private async Task DecodeSheetBitmapAsync(int sheet)
    {
        SKBitmap? bitmap = null;
        try
        {
            if (_previewSheets is not null && sheet >= 0 && sheet < _previewSheets.Length
                && _previewSheets[sheet] is { } bytes)
            {
                bitmap = SKBitmap.Decode(bytes);
            }
        }
        catch
        {
            bitmap = null;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            _previewSheetLoading.Remove(sheet);
            if (bitmap is null || _tornDown || _previewSheets is null
                || sheet < 0 || sheet >= _previewSheets.Length || _previewSheets[sheet] is null)
            {
                bitmap?.Dispose();
                return;
            }

            _previewSheetBitmaps[sheet] = bitmap;
            _previewSheetOrder.Enqueue(sheet);
            while (_previewSheetOrder.Count > 2)
            {
                int old = _previewSheetOrder.Dequeue();
                if (old == _previewRequestedSheet)
                {
                    continue;   // 当前正在看的那张不挤掉
                }

                if (_previewSheetBitmaps.Remove(old, out SKBitmap? stale))
                {
                    if (ReferenceEquals(_previewPaintSheet, stale))
                    {
                        _previewPaintSheet = null;
                        _previewPaintSheetIndex = -1;
                    }

                    stale.Dispose();
                }
            }

            if (sheet == _previewRequestedSheet)
            {
                _previewPaintSheet = bitmap;
                _previewPaintSheetIndex = sheet;
                SeekPreviewCanvas?.Invalidate();
            }

            ProbeLog($"sheet {sheet} decoded {bitmap.Width}x{bitmap.Height}");
        });
    }

    /// <summary>画布绘制：从整张 SKBitmap 里取当前格（源矩形）铺满 160×90 卡片。</summary>
    private void OnSeekPreviewPaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        SKCanvas canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.Black);
        SKBitmap? sheet = _previewPaintSheet;
        if (sheet is null || _previewSpriteInfo is not { } info)
        {
            return;
        }

        double cellW = Math.Max(1, info.CellWidth);
        double cellH = Math.Max(1, info.CellHeight);
        float sx = (float)(_previewPaintCol * cellW);
        float sy = (float)(_previewPaintRow * cellH);
        // 整格都画（竖屏不再只取顶部 16:9 一条）
        var src = new SKRect(sx, sy, sx + (float)cellW, sy + (float)cellH);
        var dst = new SKRect(0, 0, e.Info.Width, e.Info.Height);
        canvas.DrawBitmap(sheet, src, dst, PreviewSampling);
    }

    private void ScheduleHideSeekPreview()
    {
        if (DispatcherQueue is null)
        {
            HideSeekPreview();
            return;
        }

        if (_seekPreviewHideTimer is null)
        {
            DispatcherQueueTimer timer = DispatcherQueue.CreateTimer();
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (!_progressHover && !_scrubbing)
                {
                    HideSeekPreview();
                }
            };
            _seekPreviewHideTimer = timer;
        }

        _seekPreviewHideTimer.Stop();
        _seekPreviewHideTimer.Interval = TimeSpan.FromMilliseconds(220);
        _seekPreviewHideTimer.Start();
    }

    private void CancelSeekPreviewHide() => _seekPreviewHideTimer?.Stop();

    private void HideSeekPreview([System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        _seekPreviewHideTimer?.Stop();
        ProbeLog("hide ← " + caller);
        if (SeekPreviewCard is not null)
        {
            SeekPreviewCard.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>探针：卡片/图片的真实布局与 Source 状态落一行（定位"黑卡"用，稳定后删）。</summary>
    private void ProbeVisual(string tag)
    {
        if (!ProbeOn || SeekPreviewCard is null || SeekPreviewCanvas is null)
        {
            return;
        }

        ProbeLog($"{tag}: card={SeekPreviewCard.Visibility} "
            + $"canvas={SeekPreviewCanvas.ActualWidth:F0}x{SeekPreviewCanvas.ActualHeight:F0} "
            + $"sheet={_previewPaintSheetIndex} cell={_previewPaintCol},{_previewPaintRow} "
            + $"cardPos={SeekPreviewMove.X:F0},{SeekPreviewMove.Y:F0}");
    }

    private static readonly bool ProbeOn =
        Environment.GetEnvironmentVariable("WDY_SEEK_PREVIEW_PROBE") == "1";

    private static void ProbeLog(string line)
    {
        if (!ProbeOn)
        {
            return;
        }

        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "seek-preview-probe.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
        }
        catch
        {
            // 探针失败不影响业务
        }
    }

    /// <summary>
    /// 进条就预取整组预览雪碧图的字节（用户拍板：预取，不等悬停）。
    /// 先查 video-cache/preview 里的磁盘字节（启动垫底的缓存条目就靠这份），没命中才走签名 URL；
    /// 在线取到的组顺手落盘。失败静默——滑块退回系统秒数气泡，不影响播放。
    /// </summary>
    private void PrefetchSeekPreview()
    {
        SeekPreview? shown = PreviewSprite;
        string itemId = ItemId ?? string.Empty;
        ProbeLog(shown is null
            ? $"dp: null id={itemId}"
            : $"dp: frames={shown.Frames} durMs={shown.DurationMs} sheets={shown.Sheets.Count} "
              + $"grid={shown.Cols}x{shown.Rows} cell={shown.CellWidth}x{shown.CellHeight} itv={shown.IntervalMs}ms id={itemId}");

        _previewSpriteCts?.Cancel();
        _previewSpriteCts = null;
        _previewSheets = null;
        _previewSpriteReady = false;
        _previewSpriteInfo = null;
        _previewRequestedSheet = -1;
        _previewPaintSheet = null;
        _previewPaintSheetIndex = -1;
        _previewDrawnSheet = -1;
        _previewDrawnCol = -1;
        _previewDrawnRow = -1;
        _lastPreviewSecond = -1;
        _previewSheetLoading.Clear();
        foreach (SKBitmap bitmap in _previewSheetBitmaps.Values)
        {
            bitmap.Dispose();
        }

        _previewSheetBitmaps.Clear();
        _previewSheetOrder.Clear();
        SeekPreviewCanvas?.Invalidate();

        HideSeekPreview();
        if (ProgressSlider is not null)
        {
            ProgressSlider.IsThumbToolTipEnabled = true;
        }

        // 没有元数据但有条目 id 也可能命中磁盘（老缓存/刚落盘的组）；两样都没有才收手。
        if (shown is null && itemId.Length == 0)
        {
            return;
        }

        if (shown is not null && (shown.Sheets.Count == 0 || shown.Frames <= 1
            || shown.IntervalMs <= 0 || shown.Cols <= 0 || shown.Rows <= 0))
        {
            return;
        }

        _previewSpriteInfo = shown;
        var cts = new CancellationTokenSource();
        _previewSpriteCts = cts;
        _ = PrefetchSeekPreviewAsync(shown, itemId, cts.Token);
    }

    private async Task PrefetchSeekPreviewAsync(SeekPreview? info, string itemId, CancellationToken ct)
    {
        // 先吃磁盘：启动垫底的条目只有过期签名 URL，字节在这儿。
        if (itemId.Length > 0)
        {
            (SeekPreview? Info, byte[]?[] Sheets)? disk = await Task.Run(() =>
            {
                return SeekPreviewDiskCache.TryLoad(itemId, out SeekPreview? diskInfo, out byte[]?[] diskSheets)
                    ? (diskInfo, diskSheets)
                    : ((SeekPreview?)null, Array.Empty<byte[]?>());
            }, ct).ConfigureAwait(false);

            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (disk is { Info: not null } hit && hit.Sheets.Any(static s => s is not null))
            {
                ProbeLog($"disk hit id={itemId} sheets={hit.Sheets.Length}");
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    _previewSpriteInfo = hit.Info;
                    ApplySeekPreview(hit.Info, hit.Sheets);
                });
                return;
            }
        }

        if (info is null)
        {
            return;   // 磁盘也没有，且没有可用的签名 URL：这一条就没有预览
        }

        if (info.Sheets.All(static url => url.StartsWith("disk:", StringComparison.Ordinal)))
        {
            ProbeLog($"disk placeholder id={itemId} no bytes");
            return;   // 落盘只存形状不存 URL：磁盘没命中就别拿占位串发请求
        }

        try
        {
            using var handler = new System.Net.Http.SocketsHttpHandler
            {
                Proxy = ProxyConfig.For(ProxyConfig.ScopeMedia),
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            using var gate = new SemaphoreSlim(2, 2);

            async Task<byte[]?> DownloadAsync(string url)
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    byte[]? viaPlugin = await WinDouYin.Service.ResourceFetcher.TryGetBytesAsync(
                        WinDouYin.Contracts.ResourceKind.PreviewSheet, url, ct).ConfigureAwait(false);
                    if (viaPlugin is not null)
                    {
                        return viaPlugin;
                    }

                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Referrer = new Uri("https://www.douyin.com/");
                    req.Headers.TryAddWithoutValidation("User-Agent",
                        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36");

                    using HttpResponseMessage resp = await http
                        .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        ProbeLog($"http: {(int)resp.StatusCode} {ShortUrl(url)}");
                        return null;
                    }

                    byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                    ProbeLog($"sheet bytes={bytes.Length} head={(bytes.Length >= 2 ? $"{bytes[0]:X2}{bytes[1]:X2}" : "--")}");
                    return bytes;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ProbeLog($"http: {ex.GetType().Name} {ShortUrl(url)}");
                    return null;
                }
                finally
                {
                    gate.Release();
                }
            }

            byte[]?[] sheets = await Task.WhenAll(info.Sheets.Select(DownloadAsync)).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            int ok = sheets.Count(static s => s is not null);
            ProbeLog($"sheets: {ok}/{sheets.Length}");
            if (ok == 0)
            {
                MfLog.Write("app: 预览图全取失败 · " + ShortUrl(info.Sheets[0]));
                return;
            }

            SeekPreviewDiskCache.Save(itemId, info, sheets);   // 下次启动直接吃磁盘，不等签名 URL
            DispatcherQueue.TryEnqueue(() => ApplySeekPreview(info, sheets));
        }
        catch (OperationCanceledException)
        {
            // 换条/拆台取消：正常路径
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 预览图取失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private void ApplySeekPreview(SeekPreview info, byte[]?[] sheets)
    {
        if (!ReferenceEquals(info, _previewSpriteInfo) || ProgressSlider is null || SeekPreviewCanvas is null)
        {
            return;   // 换条了（或控件还没初始化），这一发丢掉
        }

        int cols = info.Cols > 0 ? info.Cols : 5;
        int rows = info.Rows > 0 ? info.Rows : 5;
        int cellW = info.CellWidth;
        int cellH = info.CellHeight;

        // 老报文可能不带 img_x_size/img_y_size：用第一张图的实际像素除格数补一次
        byte[]? first = sheets.FirstOrDefault(static s => s is not null);
        if ((cellW <= 0 || cellH <= 0) && first is not null && TryReadJpegSize(first, out int sheetW, out int sheetH))
        {
            cellW = sheetW / Math.Max(1, cols);
            cellH = sheetH / Math.Max(1, rows);
        }

        if (cellW < 8 || cellH < 8)
        {
            MfLog.Write($"app: 预览图尺寸异常 {cellW}x{cellH} frames={info.Frames}");
            return;
        }

        _previewSpriteInfo = info with { Cols = cols, Rows = rows, CellWidth = cellW, CellHeight = cellH };
        _previewSheets = sheets;
        _previewSpriteReady = true;

        // 卡片按格子的实际比例：长边固定 160，短边自然缩（竖屏就是竖卡）
        double drawScale = Math.Min(160.0 / cellW, 160.0 / cellH);
        _previewCardW = Math.Max(40, cellW * drawScale);
        _previewCardH = Math.Max(40, cellH * drawScale);
        if (SeekPreviewCard is not null)
        {
            SeekPreviewCard.Width = _previewCardW;
            SeekPreviewCard.Height = _previewCardH;
        }

        if (ProgressSlider is not null)
        {
            ProgressSlider.IsThumbToolTipEnabled = false;   // 自绘卡片里带时间，别再叠系统气泡
        }

        ProbeLog($"ready: sheets={sheets.Length} grid={cols}x{rows} cell={cellW}x{cellH}");
        MfLog.Write($"app: 预览图就绪 sheets={sheets.Length} frames={info.Frames} grid={cols}x{rows} cell={cellW}x{cellH}");

        // 自测探针（无人值守验证悬停卡）：WDY_SEEK_PREVIEW_PROBE=1 时把面板摆上来、
        // 在固定时间点亮一次卡片，截图核对切图与时间码。正常启动不带这个环境变量。
        if (Environment.GetEnvironmentVariable("WDY_SEEK_PREVIEW_PROBE") == "1")
        {
            ShowPanel();
            PanelTransform.Y = 0;
            ControlPanel.Opacity = 1;
            _progressHover = true;
            ShowSeekPreview(Math.Min(30, info.DurationMs / 1000.0), Math.Max(40, ProgressSlider!.ActualWidth / 2));
        }
        else if (_progressHover)
        {
            ShowSeekPreview(_scrubbing ? ProgressSlider!.Value : TimeAtProgressX(_progressHoverX), _progressHoverX);
        }
    }

    private static string ShortUrl(string url) => url.Length <= 60 ? url : url[..60] + "…";

    /// <summary>只认 JPEG 的 SOF 段（big_thumbs 实测 fext=jpg）；读不出来就不出预览。</summary>
    private static bool TryReadJpegSize(byte[] data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
        {
            return false;
        }

        int i = 2;
        while (i + 9 < data.Length)
        {
            if (data[i] != 0xFF)
            {
                i++;
                continue;
            }

            byte marker = data[i + 1];
            if (marker is 0xD8 or 0xD9 || marker is >= 0xD0 and <= 0xD7)
            {
                i += 2;
                continue;
            }

            int length = (data[i + 2] << 8) | data[i + 3];
            if (length < 2 || i + 2 + length > data.Length)
            {
                return false;
            }

            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                height = (data[i + 5] << 8) | data[i + 6];
                width = (data[i + 7] << 8) | data[i + 8];
                return width > 0 && height > 0;
            }

            i += 2 + length;
        }

        return false;
    }

    /// <summary>MF 的 seek 落点直接给播放会话；读不到源（已拆台/未装载）就什么都不做。</summary>
    private void SeekToSlider()
    {
        _scrubbing = false;
        if (_tornDown || (_player.Source is null && !_player.Software))
        {
            MfLog.Write($"seek: 跳过 · torn={_tornDown} source={(_player.Source is null ? "null" : "有")} software={_player.Software}");
            return;
        }

        bool wasEnded = _ended;
        _player.PlaybackSession.Position = TimeSpan.FromSeconds(ProgressSlider.Value);
        if (wasEnded)
        {
            _ended = false;
            _transport.Start();
            if (_player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
            {
                _player.Play();
            }
        }

        UpdateTimeLabel();

        // 跳转后把在飞的弹幕按新位置摆好（位置 = 视频时间 − 这条的时间）
        SeekDanmaku(ProgressSlider.Value);
    }

    /// <summary>
    /// 键盘左右键：在当前播放点上前后拨 <paramref name="seconds"/> 秒（夹在 0..总长之间）。
    /// 只拨视频——图文帖/长文没有主播放源，直播没有总长，都直接不动。落点与拖进度条那一发同一个：
    /// 进度条、时间字、弹幕表一起对齐；换档还没落地的那笔续播账当场销掉（用户亲手给的落点优先）。
    /// </summary>
    /// <summary>
    /// 快捷键入口：按动作 Tag 走与点那颗按钮完全相同的路（Tag 与键位的唯一事实源见 <see cref="ShortcutActions"/>）。
    /// 开关类一律拨控件自己那一枚，让它的 Checked/Toggled 走原处理器——写设置、弹提示、同步两页都在那条路上。
    /// 认不出的 Tag、以及这一档还没有对应能力的（关注 / 不感兴趣 / 相关推荐）回 false，由调用方把键放走。
    /// </summary>
    public bool InvokeShortcut(string tag)
    {
        if (_tornDown)
        {
            return false;
        }

        switch (tag)
        {
            case "like":
                _ = ToggleLikeAsync();
                return true;

            case "collect":
                OnFavoriteClick(FavoriteButton, new RoutedEventArgs());
                return true;

            case "author":
                OpenAuthor();
                return true;

            case "comment":
                OnCommentClick(CommentButton, new RoutedEventArgs());
                return true;

            case "copy-share":
                CopyShareLink();
                return true;

            // 「推荐给朋友」就是点分享那枚：面板里是好友列表 + 复制 + 系统分享
            case "recommend-friend":
                ShareFlyout.ShowAt(RepostButton);
                return true;

            case "danmaku":
                DanmakuToggle.IsChecked = !(DanmakuToggle.IsChecked == true);
                return true;

            case "clear-screen":
                ClearScreenToggle.IsOn = !ClearScreenToggle.IsOn;
                return true;

            case "auto-play":
                AutoPlayToggle.IsOn = !AutoPlayToggle.IsOn;
                return true;

            case "page-fullscreen":
                Chrome.SetImmersive(!Chrome.Immersive);
                return true;

            case "fullscreen":
                OnFullscreenClick(FullscreenButton, new RoutedEventArgs());
                return true;

            case "watch-later":
                OnWatchLaterClick(WatchLaterButton, new RoutedEventArgs());
                return true;

            case "mini-player":
                ToggleMiniPlayer();
                return true;

            case "pause":
                TogglePlayPause();
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Shift + / Shift -：按 5 一档调视频音量。写的是共享设置那一枚（与音量条、滚轮、静音图标同一个值），
    /// 「统一音量」的联动扇出照旧由设置 VM 负责。
    /// </summary>
    public void AdjustVolume(int delta) =>
        AppSettings().VideoVolume = Math.Clamp(AppSettings().VideoVolume + delta, 0, 100);

    public double SeekBy(double seconds, bool quiet = false)
    {
        if (_tornDown || seconds == 0 || (_player.Source is null && !_player.Software))
        {
            return 0;
        }

        var session = _player.PlaybackSession;
        double total = session.NaturalDuration.TotalSeconds;
        if (total <= 0 || !session.CanSeek)
        {
            return 0;
        }

        // 播完后的位置是“尾帧/墙钟”，不是用户想继续看的位置；从 0 起算更符合重播直觉。
        double from = _ended ? 0 : session.Position.TotalSeconds;
        double target = Math.Clamp(from + seconds, 0, Math.Max(0, total - 0.25));
        if (Math.Abs(target - from) < 0.05)
        {
            return 0;   // 已经在头/尾上了：不动，也不弹那句假话
        }

        _resumeTarget = 0;

        try
        {
            session.Position = TimeSpan.FromSeconds(target);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 键盘跳转失败 " + ex.GetType().Name + " · " + ex.Message);
            return 0;
        }

        if (_ended)
        {
            _ended = false;
            _transport.Start();
            if (session.PlaybackState != MediaPlaybackState.Playing)
            {
                _player.Play();
            }
        }

        ProgressSlider.Value = target;
        UpdateTimeLabel();
        SeekDanmaku(target);

        // quiet：手柄连拨时由调用方统一报"这一整段累计拨了多少"，这里不逐发弹
        if (!quiet)
        {
            Toast(target > from ? $"快进 {target - from:0} 秒" : $"后退 {from - target:0} 秒");
        }

        return target - from;
    }

    /// <summary>
    /// 手柄连拨进度时的累计提示：一次连续拨动里报"总共拨了多少"，不是每一发都重新报一遍。
    /// 由调用方把每发实际拨动的秒数累加后传进来（带符号：正＝快进，负＝后退）。
    /// </summary>
    public void ShowSeekToast(double accumulatedSeconds)
    {
        if (Math.Abs(accumulatedSeconds) < 0.5)
        {
            return;
        }

        Toast(accumulatedSeconds > 0
            ? $"快进 {accumulatedSeconds:0} 秒"
            : $"后退 {-accumulatedSeconds:0} 秒");
    }
}
