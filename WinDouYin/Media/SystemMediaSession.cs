using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Windows.Media;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Streams;
using WinDouYin.Controls;

namespace WinDouYin;

/// <summary>
/// Windows 操作中心那张「媒体播放」卡片（SMTC）的发布端——手动控制路线。
///
/// 为什么必须手动：官方文档明确——每个 active MediaPlayer 都会在 SMTC 里各建一张卡。
/// 推荐流是乒乓架构（台前 + 候场两个 player 同时在播），自动集成必然挂两张卡，
/// 上一首/下一首作用于「当前选中的那张」，于是表现为「关旧的开新的、切到第二个卡片」。
/// 多 player 想要单卡，官方唯一正解就是关掉所有 player 的自动集成、自己发一张卡。
///
/// 实现：持有一个专用的宿主 MediaPlayer（关 CommandManager、永不设 Source），
/// 只用它暴露的 SystemMediaTransportControls 发唯一的卡片。它不参与播放，因此不随
/// 乒乓切换而销毁/重建——卡片稳定是一张。所有元数据走 DisplayUpdater、按钮走
/// ButtonPressed（手动路线下这两条才有效）。
///
/// 实测（独立探针）：关掉 CommandManager 后，用 player.SystemMediaTransportControls 的
/// DisplayUpdater 发标题，全局会话列表里出现且只出现一张带该标题的卡；GetForCurrentView()
/// 在非打包 WinUI3 里抛 Invalid window handle，不可用，故走宿主 player 路线。
/// </summary>
public static class SystemMediaSession
{
    private static readonly object Gate = new();

    // 唯一的宿主播放器：关自动集成、不设源，只为拿一枚稳定的 SystemMediaTransportControls。
    private static readonly MediaPlayer Host = new();
    private static readonly SystemMediaTransportControls Smtc = Host.SystemMediaTransportControls;

    private static StagePlayer? _stage;
    private static DispatcherQueue? _ui;
    private static bool _initialized;

    private static string? _coverKey;
    private static StorageFile? _coverFile;
    private static string? _title;
    private static string? _subtitle;

    /// <summary>
    /// 上一首/下一首的宿主入口。由 MainWindow 注册到它的全局换条路（SkipGlobalVideo），
    /// 与系统热键、键盘上下键走同一条——带小窗守卫、只认台前视频页。没注册就当禁用。
    /// </summary>
    private static Action<int>? _skipHandler;

    static SystemMediaSession()
    {
        try
        {
            Host.CommandManager.IsEnabled = false;   // 关自动集成：宿主自己不产卡，我们手动发
        }
        catch (Exception ex)
        {
            MfLog.Write("smtc: 宿主关自动联动抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
        Smtc.IsEnabled = true;
        Smtc.ButtonPressed += OnButtonPressed;
        Smtc.PlaybackPositionChangeRequested += OnSeekRequested;
    }

    /// <summary>宿主登记上一首/下一首回调。direction: 1=下一首，-1=上一首。</summary>
    public static void RegisterSkipHandler(Action<int>? handler)
    {
        lock (Gate)
        {
            _skipHandler = handler;
        }
        // 手动路线下按钮亮灭就是 smtc.IsXxxEnabled
        bool canSkip = handler is not null;
        try
        {
            Smtc.IsNextEnabled = canSkip;
            Smtc.IsPreviousEnabled = canSkip;
        }
        catch
        {
            // 刷按钮失败不影响换条本身
        }
    }

    /// <summary>
    /// 初始化唯一的媒体会话。在任何舞台发布前调一次：打开播放/暂停/上一首/下一首按钮。
    /// </summary>
    private static void EnsureInitialized()
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            Smtc.IsPlayEnabled = true;
            Smtc.IsPauseEnabled = true;
            Smtc.IsNextEnabled = _skipHandler is not null;
            Smtc.IsPreviousEnabled = _skipHandler is not null;
            MfLog.Write("smtc: 手动会话已建");
        }
        catch (Exception ex)
        {
            MfLog.Write("smtc: 建会话抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>
    /// 当前舞台接管发布权。手动路线下所有 player 都已关自动集成、卡片只有宿主这一张，
    /// 所以这里不开关任何 player 的联动，只记下「谁在放」——遥控（播放/暂停/拖动/换条）
    /// 要回灌到它，Publish/UpdateStatus/UpdateTimeline 也只认它。
    /// </summary>
    public static void SetActive(StagePlayer stage, DispatcherQueue ui)
    {
        EnsureInitialized();
        lock (Gate)
        {
            _stage = stage;
            _ui = ui;
        }
        MfLog.Write("smtc: 接管发布权 " + Environment.TickCount64);
    }

    /// <summary>换条时更新唯一卡片的标题/作者/封面。只有当前持有发布权的舞台发得出去。</summary>
    public static void Publish(StagePlayer stage, string? title, string? subtitle, string? coverUrl)
    {
        StorageFile? cover;
        lock (Gate)
        {
            if (!ReferenceEquals(_stage, stage))
            {
                return;   // 候场那条也在换条，但它不配占卡片
            }
            _title = title;
            _subtitle = subtitle;
            cover = _coverFile;
        }

        string key = coverUrl ?? string.Empty;
        bool coverChanged = key.Length > 0 && !string.Equals(key, _coverKey, StringComparison.Ordinal);
        if (coverChanged)
        {
            lock (Gate)
            {
                _coverKey = key;
                _coverFile = null;   // 新条还没下到图，先别拿上一条的封面盖
            }
        }

        ApplyMeta(title, subtitle, coverChanged ? null : cover);
        if (coverChanged)
        {
            _ = LoadCoverAsync(stage, key);
        }

        MfLog.Write($"smtc: 发布 {title} · {subtitle}");
    }

    /// <summary>把标题/作者/封面设到唯一卡片的 DisplayUpdater 上（手动路线的元数据入口）。
    /// DisplayUpdater.Update 提交完整快照，所以每发都把当前封面带上，避免后发把封面冲掉。</summary>
    private static void ApplyMeta(string? title, string? subtitle, StorageFile? cover)
    {
        try
        {
            var updater = Smtc.DisplayUpdater;
            updater.Type = MediaPlaybackType.Video;
            // 卡片标题由系统换行渲染，完整的视频描述会撑五六行、把封面挤成一条。
            // 按两行宽度截断（中文/全角算 2、英数算 1），超出的用省略号收尾。
            updater.VideoProperties.Title = TruncateForCard(title);
            updater.VideoProperties.Subtitle = subtitle ?? string.Empty;
            if (cover is not null)
            {
                updater.Thumbnail = RandomAccessStreamReference.CreateFromFile(cover);
            }
            updater.Update();
        }
        catch (Exception ex)
        {
            MfLog.Write("smtc: 发布元数据抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>
    /// 卡片标题截成两行：每行约 15 个中文字（width 60），中文/全角算 2、英数算 1。
    /// 超预算就截断并在末尾补省略号；顺带把标题自带的换行/回车压成空格，
    /// 否则视频描述里的多行会直接把卡片撑成好几行。
    /// </summary>
    private static string TruncateForCard(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        const int budget = 60;
        int width = 0;
        var sb = new StringBuilder(budget);
        foreach (char c in text)
        {
            // 标题里自带的换行撑行数，压成空格
            char ch = c is '\r' or '\n' or '\t' ? ' ' : c;
            int w = IsFullWidth(ch) ? 2 : 1;
            if (width + w > budget)
            {
                sb.Append('…');
                break;
            }
            sb.Append(ch);
            width += w;
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>中文、全角标点/假名/韩文按双宽计算，其余按单宽。</summary>
    private static bool IsFullWidth(char c) =>
        c >= 0x1100 && (
            c <= 0x115F ||                       // 韩文字母 Jamo
            c == 0x2329 || c == 0x232A ||
            (c >= 0x2E80 && c <= 0xA4CF && c != 0x303F) ||
            (c >= 0xAC00 && c <= 0xD7A3) ||       // 韩文音节
            (c >= 0xF900 && c <= 0xFAFF) ||
            (c >= 0xFE10 && c <= 0xFE19) ||
            (c >= 0xFE30 && c <= 0xFE6F) ||
            (c >= 0xFF00 && c <= 0xFF60) ||
            (c >= 0xFFE0 && c <= 0xFFE6));

    private static async Task LoadCoverAsync(StagePlayer stage, string url)
    {
        try
        {
            StorageFile? file = await CoverCache.ResolveAsync(url);
            if (file is null)
            {
                DispatcherQueue? ui0;
                string? t0, s0;
                lock (Gate) { ui0 = _ui; t0 = _title; s0 = _subtitle; }
                if (ui0 is not null && !ui0.HasThreadAccess)
                {
                    ui0.TryEnqueue(() => ApplyMeta(t0, s0, null));
                }
                else
                {
                    ApplyMeta(t0, s0, null);
                }
                return;
            }

            lock (Gate)
            {
                _coverFile = file;
            }

            DispatcherQueue? ui;
            string? title, subtitle;
            lock (Gate)
            {
                ui = _ui;
                title = _title;
                subtitle = _subtitle;
            }
            void Apply()
            {
                // 换条竞态：下载这一会儿发布权已经转到别的条了，就别用旧图盖新卡片
                lock (Gate)
                {
                    if (!ReferenceEquals(_stage, stage) || !string.Equals(_coverKey, url, StringComparison.Ordinal))
                    {
                        return;
                    }
                }
                ApplyMeta(title, subtitle, file);
                MfLog.Write("smtc: 封面已上卡片");
            }
            if (ui is not null && !ui.HasThreadAccess)
            {
                ui.TryEnqueue(Apply);
            }
            else
            {
                Apply();
            }
        }
        catch (Exception ex)
        {
            MfLog.Write("smtc: 封面下载抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>时间轴。duration 非正只发位置（直播/无时长场景）。</summary>
    public static void UpdateTimeline(StagePlayer stage, TimeSpan position, TimeSpan duration)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(_stage, stage)) return;
        }
        try
        {
            var p = new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                MinSeekTime = TimeSpan.Zero,
                Position = position < TimeSpan.Zero ? TimeSpan.Zero : position,
            };
            if (duration > TimeSpan.Zero)
            {
                p.EndTime = duration;
                p.MaxSeekTime = duration;
            }
            Smtc.UpdateTimelineProperties(p);
        }
        catch (Exception ex)
        {
            MfLog.Write("smtc: 时间轴抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>播放状态跟着播放核走，卡片上的图标才知道是三角还是双竖。</summary>
    public static void UpdateStatus(StagePlayer stage, MediaPlaybackState state)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(_stage, stage)) return;
        }
        Smtc.PlaybackStatus = state switch
        {
            MediaPlaybackState.Playing => MediaPlaybackStatus.Playing,
            MediaPlaybackState.Paused => MediaPlaybackStatus.Paused,
            MediaPlaybackState.Buffering => MediaPlaybackStatus.Changing,
            MediaPlaybackState.Opening => MediaPlaybackStatus.Changing,
            _ => MediaPlaybackStatus.Stopped,
        };
    }

    /// <summary>舞台拆台：卡片收掉，发布权让给下一条。只有当前发布者能收。</summary>
    public static void Release(StagePlayer stage)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(_stage, stage)) return;
            _stage = null;
            _ui = null;
            _coverKey = null;
            _coverFile = null;
            _title = null;
            _subtitle = null;
        }
        try
        {
            Smtc.PlaybackStatus = MediaPlaybackStatus.Closed;
            MfLog.Write("smtc: 卡片已收");
        }
        catch (Exception ex)
        {
            MfLog.Write("smtc: 收卡片抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>
    /// 舞台退场（乒乓换台，旧页转候场）：手动路线下卡片唯一且常驻，不随 player 销毁，
    /// 所以这里无需关任何 player 的联动——保留空实现，供 MfStageControl 的调用点兼容。
    /// </summary>
    public static void Yield(StagePlayer stage)
    {
        // 手动路线：无操作。卡片是宿主那一张，旧 player 暂停不影响它。
    }

    private static void OnButtonPressed(SystemMediaTransportControls sender,
        SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        StagePlayer? stage;
        DispatcherQueue? ui;
        lock (Gate)
        {
            if (!ReferenceEquals(sender, Smtc)) return;
            stage = _stage;
            ui = _ui;
        }
        if (stage is null || ui is null) return;

        ui.TryEnqueue(() =>
        {
            // 上一首/下一首 = 换条，走宿主的全局换条路（带小窗守卫、只认台前页）
            if (args.Button is SystemMediaTransportControlsButton.Next
                or SystemMediaTransportControlsButton.Previous)
            {
                DispatchSkip(args.Button == SystemMediaTransportControlsButton.Next ? 1 : -1, "ButtonPressed");
                return;
            }
            try
            {
                switch (args.Button)
                {
                    case SystemMediaTransportControlsButton.Play:
                        stage.Play();
                        break;
                    case SystemMediaTransportControlsButton.Pause:
                        stage.Pause();
                        break;
                }
                MfLog.Write("smtc: 遥控 " + args.Button);
            }
            catch (Exception ex)
            {
                MfLog.Write("smtc: 遥控抛了 " + ex.GetType().Name + " · " + ex.Message);
            }
        });
    }

    private static void OnSeekRequested(SystemMediaTransportControls sender,
        PlaybackPositionChangeRequestedEventArgs args)
    {
        StagePlayer? stage;
        DispatcherQueue? ui;
        lock (Gate)
        {
            if (!ReferenceEquals(sender, Smtc)) return;
            stage = _stage;
            ui = _ui;
        }
        if (stage is null || ui is null) return;

        TimeSpan target = args.RequestedPlaybackPosition;
        ui.TryEnqueue(() =>
        {
            try
            {
                if (stage.PlaybackSession.CanSeek)
                {
                    stage.PlaybackSession.Position = target;
                    MfLog.Write($"smtc: 拖到 {target.TotalSeconds:F1}s");
                }
            }
            catch (Exception ex)
            {
                MfLog.Write("smtc: 拖动抛了 " + ex.GetType().Name + " · " + ex.Message);
            }
        });
    }

    /// <summary>把换条意图交给宿主登记的全局换条路；没登记就记一行，便于判读按钮是否在响。</summary>
    private static void DispatchSkip(int direction, string source)
    {
        Action<int>? skip;
        lock (Gate)
        {
            skip = _skipHandler;
        }
        try
        {
            skip?.Invoke(direction);
            MfLog.Write("smtc: 换条 " + source + " dir=" + direction + (skip is null ? "（无宿主回调）" : ""));
        }
        catch (Exception ex)
        {
            MfLog.Write("smtc: 换条抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>封面本地缓存：按 URL 哈希命名，落在 %LocalAppData%\WinDouYin\smtc-cover，
    /// 与 session.cookies.json 等同一套落盘约定（非打包 WinUI3 应用不能用 ApplicationData.Current）。</summary>
    private static class CoverCache
    {
        private const int MaxEntries = 24;
        private const string UserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/154.0.0.0 Safari/537.36 Edg/154.0.0.0";
        private const string Referer = "https://www.douyin.com/";

        private static readonly HttpClient Http = new();
        private static readonly object CacheGate = new();
        private static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "smtc-cover");

        public static async Task<StorageFile?> ResolveAsync(string url)
        {
            try
            {
                string name = Hash(url) + ".img";
                Directory.CreateDirectory(Dir);
                string path = Path.Combine(Dir, name);

                if (File.Exists(path))
                {
                    return await StorageFile.GetFileFromPathAsync(path);
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                request.Headers.TryAddWithoutValidation("Referer", Referer);
                request.Headers.TryAddWithoutValidation("Accept", "image/*");
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                if (!response.IsSuccessStatusCode)
                {
                    MfLog.Write("smtc: 封面 HTTP " + (int)response.StatusCode);
                    return null;
                }

                byte[] bytes = await response.Content.ReadAsByteArrayAsync();
                File.WriteAllBytes(path, bytes);
                Trim();
                return await StorageFile.GetFileFromPathAsync(path);
            }
            catch (Exception ex)
            {
                MfLog.Write("smtc: 封面缓存抛了 " + ex.GetType().Name + " · " + ex.Message);
                return null;
            }
        }

        private static void Trim()
        {
            lock (CacheGate)
            {
                var fileNames = Directory.GetFiles(Dir, "*.img");
                if (fileNames.Length <= MaxEntries) return;
                Array.Sort(fileNames, (a, b) =>
                    File.GetLastWriteTimeUtc(a).CompareTo(File.GetLastWriteTimeUtc(b)));
                for (int i = 0; i < fileNames.Length - MaxEntries; i++)
                {
                    try { File.Delete(fileNames[i]); } catch { }
                }
            }
        }

        private static string Hash(string url)
        {
            byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(url));
            return Convert.ToHexString(bytes, 0, 12).ToLowerInvariant();
        }
    }
}
