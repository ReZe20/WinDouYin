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
    private void Load(string url)
    {
        StageSwitchTrace.Mark("stage.load", TraceSinkId,
            data: $"standby={(_standby ? 1 : 0)} torn={(_tornDown ? 1 : 0)} same={(!string.IsNullOrEmpty(url) && url == _playing ? 1 : 0)} url={UrlStub(url)}");

        // 候场阶段同一 URL 的重复 Load 是舞台层重复盖幕/重复预载的源头：
        // 判定必须发生在清 _pendingLoad、ShowCurtain、SetLoading 之前。
        if (StandbyPreloadDedupPolicy.ShouldSkip(_standby, url, _preloadUrl))
        {
            StageSwitchTrace.Mark("stage.preload.skip", TraceSinkId,
                data: $"reason=already-requested url={UrlStub(url)}");
            return;
        }
        _preloadUrl = string.Empty;

        // 这次目标取代旧的候场预约：即使回到已装载的地址、空地址或拆台态，
        // 也不能让上台时再补装旧的下一条（快下两条再回退会把第 2 条换成第 4 条）。
        _pendingLoad = string.Empty;

        // 拆台期间只落属性：Suspend 后宿主换条会改 Source，但媒体等 Resume 再开，
        // 否则缓存页每 Bind 一次就要白开一路源再马上扔掉。
        if (_tornDown)
        {
            return;
        }

        if (url.Length == 0)
        {
            return;
        }

        if (url == _playing)
        {
            StageSwitchTrace.Mark("stage.load.skip", TraceSinkId, data: "reason=same-playing");
            // 候场曾为别的条目盖幕，回到已装好的这一条时不用重装，
            // 但要恢复它的就绪状态，否则清掉旧预约后只能等硬兜底揭幕。
            if (!_opening && _player.Source is not null)
            {
                _curtainSourceReady = true;
                RequestReveal();
            }

            return;
        }

        // 图文/文章不需要播放会话，照常往下走。

        // 条目一变就先把画面遮住，且必须在下面所有分支之前：
        // 候场不预载、拖拽预览、图文/文章、回退落地这些路不一定走到 LoadAsync，可播放器上
        // 冻结的那一帧是「这一页上次播的内容」——台下页一旦滑进视口，露出的就是上一条甚至
        // 上几条（乒乓页复用时它连着 Bind 过多条却一直没机会装载）。
        // 上一轮只在 LoadAsync 开头盖幕，恰好把这些分支全漏了。
        // 图文/文章本身有满层画面，不拿封面当过渡（会盖在阅读层上）。
        _posterAllowed = !url.StartsWith(ImageScheme, StringComparison.Ordinal) && !IsArticleSource(url);
        ShowCurtain(true);

        // 候场 + 有压力：只记住地址，不装管线。一条 4K 解码面约 200MB，两条就是 745MB 那笔账；
        // 上台那一拍 Standby 翻 false 会回来补装，代价是一次约 700ms 的装载。
        if (_standby && !PreloadAllowed())
        {
            _preloadUrl = url;
            _pendingLoad = url;
            MfLog.Write("app: 候场不预载（内存压力）· " + UrlStub(url));
            // 不开第二条管线，但首块先取进缓存：上台时走缓存命中，别让换台白等 1.5~2.3 秒。
            // 用户自己在设置里关掉「候场预加载」时不预热——那是明确的省流量/省内存取舍。
            if (Service.MemoryHost.StandbyPreload && VideoDiskCache.Enabled)
            {
                StartLiteWarm(url);
            }

            return;
        }

        // native 档的候场预载：后台只开一枚 NativePlayer 并把首帧解好停住，
        // 不接交换链、不跑 render；上台时 NativePlayerPresenter 直接接管这枚实例。
        // 这条只走 StandbyPreload 允许的档位，内存压力和 SinglePipeline 仍由上面挡住。
        if (_standby && NativeStageBackend.Enabled
            && !url.StartsWith(ImageScheme, StringComparison.Ordinal) && !IsArticleSource(url))
        {
            if (_player.EnsureBackend(owned: true) && _player.Native is { } native)
            {
                _preloadUrl = url;
                _pendingLoad = url;
                // 快滑时 Bind 和上台在同一轮 UI 回调内完成，等交接结束再决定是否还需候场。
                _ui.TryEnqueue(() =>
                {
                    if (_tornDown || !_standby || _preloadUrl != url
                        || !ReferenceEquals(_player.Native, native) || !PreloadAllowed())
                    {
                        return;
                    }

                    StageSwitchTrace.Mark("stage.preload.request", TraceSinkId, data: $"url={UrlStub(url)}");
                    native.Preload(url);
                    MfLog.Write("native: 候场预载 · " + UrlStub(url));
                });
                return;
            }
        }

        // 换条了：图文帖那条解码链和实况链一律作废（见 _imagePostVersion）。
        // 不作废的话，上一帖解到一半的解码回来会把已经换成视频的舞台重新盖上图文层——
        // 实况还在上面放，底下的视频看不见；反过来也一样。
        _imagePostVersion++;
        CancelImageSlide();
        StopLiveVideo();

        // 换条先把阅读层收了：后面谁上台谁再露，别让上一篇文章盖在新视频上
        HideArticle();

        // 图文帖：Source 编码成 imagepost://url1|url2|…（见 NativeFeed.ParseCards）。
        // 不进 MF（它只吃 mp4），解出来铺到图文层，播放器停下来。
        if (url.StartsWith(ImageScheme, StringComparison.Ordinal))
        {
            _playing = url;
            _opening = false;
            _curtainSourceReady = true;   // 图文不进 MF：没有「新源」要等，图文层本身就是画面
            SetLoading(false);
            StageError.Visibility = Visibility.Collapsed;
            ShowImagePost(url[ImageScheme.Length..].Split('|'));
            _player.Source = null;
            _player.Pause();

            // 图文帖上台：上一条视频的源物当场退役（播放器已经松手，不用等下一次换条）
            Retire(_media, _mfStream, _stream, _tempPath);
            _media = null;
            _mfStream = null;
            _stream = null;
            _tempPath = null;
            return;
        }

        // 长文（文章）：Source 编码成 article://<id>（见 NativeFeed.TryBuildCard）。这类帖没有可播的
        // 视频流，正文随卡片带在 Article 这个依赖属性上，铺到文章层让用户读。播放器与图文层一律收掉。
        if (IsArticleSource(url))
        {
            _playing = url;
            _opening = false;
            _curtainSourceReady = true;   // 文章同理：阅读层铺好即可揭
            SetLoading(false);
            StageError.Visibility = Visibility.Collapsed;
            if (ImageGallery is not null && ImageGallery.Visibility == Visibility.Visible)
            {
                ImageGallery.Visibility = Visibility.Collapsed;
            }

            _player.Source = null;
            _player.Pause();

            // 同上：文章上台，上一条视频的源物当场退役
            Retire(_media, _mfStream, _stream, _tempPath);
            _media = null;
            _mfStream = null;
            _stream = null;
            _tempPath = null;

            ShowArticle();
            return;
        }

        if (ImageGallery is not null && ImageGallery.Visibility == Visibility.Visible)
        {
            ImageGallery.Visibility = Visibility.Collapsed;   // 实况在上面那发 StopLiveVideo 里已经收了
        }

        HideArticle();          // 从文章换到视频/图文：阅读层收掉，正文也别挂在树上
        SetArticleModeChrome(false);

        // 别的舞台开着小窗在放它那条：这边要开始播了，先把那个小窗收掉——
        // 两条声音一起响不是谁想要的。本页自己开的小窗（同一个播放器）不动，它会跟着换台一起变
        if (MiniPlayerWindow.Current is { } mini && !ReferenceEquals(mini.Player, _player))
        {
            mini.Close();
        }

        // 首次真正要放视频时才建 native 会话，不在构造期白占一条。
        if (_player.EnsureBackend(owned: true))
        {
            _player.MfVolumeAllowed = false;
            // 刚接上 native：出画口与可见性要重算，否则 StageFrame 还收着、MF 元素占着位。
            ApplyDecodingMode(reloadOnChange: false);
        }
        else
        {
            // native 起不来：这一页真走 MF，音量必须能写到 MF 上。
            // 之前储存在门面上的「候场=0」这一拍补写一次，否则候场页会按 MF 默认音量出声。
            _player.MfVolumeAllowed = true;
            ApplyVolume();
        }

        _ = LoadAsync(url);
    }

    /// <summary>本地已保存文件（绝对路径或 file: URL）返回可读的本地路径；网络地址/图文伪协议返回 null。</summary>
    private static string? LocalMediaPathOf(string url)
    {
        if (url.Length == 0)
        {
            return null;
        }

        if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                && uri.IsFile && File.Exists(uri.LocalPath)
                    ? uri.LocalPath
                    : null;
        }

        return Path.IsPathRooted(url) && File.Exists(url) ? url : null;
    }

    /// <summary>
    /// 日志里的地址标识：query 里只挑 video_id 出来，别把带签名的整条地址落盘。
    /// 一条视频一个页面，每页都以 host+path 开头，没有这个 id 日志里就分不出是哪一条。
    /// </summary>
    private static string UrlStub(string url)
    {
        int cut = url.IndexOf('?');
        if (cut <= 0)
        {
            return url;
        }

        string? id = VideoIdOf(url);
        return id is null ? url[..cut] : url[..cut] + "?video_id=" + id;
    }

    /// <summary>
    /// 从播放地址的 query 里取 <c>video_id</c>（原值，不解码）；没有就 null。
    /// 换档判"同一条视频"用它：转码档在 www.douyin.com、原画在 iesdouyin.com，
    /// 两边的 host/path 都不同，只有 video_id 是同一条视频的稳定标识。
    /// </summary>
    private static string? VideoIdOf(string url)
    {
        int cut = url.IndexOf('?');
        if (cut <= 0)
        {
            return null;
        }

        const string Key = "video_id=";
        string query = url[(cut + 1)..];
        int at = query.IndexOf(Key, StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        int start = at + Key.Length;
        int end = query.IndexOf('&', start);
        string raw = end > start ? query[start..end] : query[start..];
        // 原画那条是我们自己 Escape 过的；转码档的 video_id 是原样。两边都解一次再比，
        // 免得同一个 id 因为百分号编码不同被判成两条视频（那会把续播进度丢掉）。
        return Uri.UnescapeDataString(raw);
    }

    private string RoleTag() => (_standby ? "台下" : "台上") + "·v" + _loadVersion;

    /// <summary>
    /// 日志里的页身份：台上/台下 + 本条地址 + 装载版本。两个舞台页的事件交织在同一个 mf.log 里，
    /// 不带上这一截就分不清「这条 Opening 是前台在等，还是幕外那条在预热」——排查换台卡顿时正缺这个。
    /// </summary>
    private string PageTag() => RoleTag() + "·" + UrlStub(_playing);

    /// <summary>
    /// 换台装载：取数走 HttpRangeStream（自带 UA/Referer，先 PrimeAsync 确认 CDN 接受分段请求），
    /// 交媒体用 MediaSource.CreateFromStream；Range 这条路走不通再回退整段落地（老的保底路）。
    /// </summary>
    private async Task LoadAsync(string url)
    {
        int version = ++_loadVersion;
        StageSwitchTrace.Mark("stage.load.async", TraceSinkId,
            data: $"version={version} standby={(_standby ? 1 : 0)} url={UrlStub(url)}");
        bool stayPaused = _pauseNextLoad;   // 这一发是不是"暂停着换的档"（认领后清掉，别漏给下一发）
        _pauseNextLoad = false;
        _playing = url;
        _opening = true;
        _ended = false;
        _switchStartedMs = Environment.TickCount64;

        StageError.Visibility = Visibility.Collapsed;
        // 幕布在 Load 换条那一刻已经盖上（含候场不预载分支），这里不再重复盖
        SetLoading(true);
        RestartLoadWatch();   // 加载圈本来就是亮的时候（连着换台），SetLoading 会直接返回，这里得补一次
        ProgressSlider.Value = 0;

        // 装载起点：后面要取首块（可能走网络）。这一行必须在取流之前——首块要是挂住了，
        // "app: Play" 那行根本不会出现，日志里就只剩一枚亮着的加载圈和一条来路不明的地址。
        long loadStarted = Environment.TickCount64;
        _loadStartedMs = loadStarted;
        MfLog.Write($"{RoleTag()} load: 起 · {UrlStub(url)}");

        // 续播点先算出来（切档那条是按**新地址**记的、回看那条是上次看到哪儿）：
        // 一路上它既要喂给 WarmAsync 预取，也要在装载落地后真跳过去。
        double resume = 0;
        double resumeTotal = 0;
        if (_progress.TryGetValue(url, out double saved) && _duration.TryGetValue(url, out double savedTotal)
            && savedTotal > 0.5 && saved > ResumeMinSeconds && saved < savedTotal - 0.5)
        {
            resume = saved;
            resumeTotal = savedTotal;
        }

        _resumeTarget = resume;
        _resumeMediaOpened = false;

        MediaSource? media = null;
        string? tempPath = null;
        HttpRangeStream? stream = null;
        IRandomAccessStream? mfStream = null;
        // mpv 自己直连取流（实例选项带 UA/Referer），MF 那条装载链一个都不建。
        // 之前无论后端都跑 HttpRangeStream + CreateFromStream + 临时文件兜底，而
        // StagePlayer.Open 的 mpv 分支只用 url，产出的 media/stream 全被丢弃——等于每条
        // 视频下两份，做完的缓冲只能等收尸，换台时内存大幅来回晃（586~704MB）。
        bool ownFetch = _player.Software;
        string? localFile = LocalMediaPathOf(url);
        string loadKind = "分段流";
        if (ownFetch)
        {
            loadKind = localFile is not null ? "本地文件 · native 直读" : "mpv 直连";
            MfLog.Write("load: " + loadKind + " · 跳过 MF 装载链");
        }
        else if (localFile is not null)
        {
            loadKind = "本地文件";
            try
            {
                media = MediaSource.CreateFromUri(new Uri(localFile));
            }
            catch (Exception ex)
            {
                if (version == _loadVersion)
                {
                    OnError("本地文件装载失败：" + ex.Message);
                }

                return;
            }
        }
        else
        {
            try
            {
                // PrimeAsync 会同步确认 CDN 接受分段请求（/play/ 那条会先 302 到 weba 节点），
                // 失败在这里就能抓到——CreateFromStream 本身不碰网络，MF 要到自己的线程上读数据才报错，那时已经来不及回退。
                stream = new HttpRangeStream(url);
                await stream.PrimeAsync();

                // 带续播点起播：先把 seek 落点附近取进内存再交给播放器，
                // 否则 MF 落到那个偏移的第一读就是同步 HTTP（100~300ms 断供），那一下就是往回切的掉帧。
                if (resumeTotal > 0)
                {
                    await stream.WarmAsync((long)(resume / resumeTotal * stream.Length), CancellationToken.None);
                }

                // 包装必须留住：换台收尸时要显式 Dispose，不能只赌 MediaSource.Dispose 会级联到它。
                mfStream = stream.AsRandomAccessStream();
                media = MediaSource.CreateFromStream(mfStream, "video/mp4");
            }
            catch (Exception rangeFailure)
            {
                // Range 这条路没走通：刚建好的流与包装还没挂到播放器上，当场松掉。
                // 原来这里只丢引用，1MB 工作缓冲要等 GC 才还、Block 区的账也一直挂着。
                try { mfStream?.Dispose(); } catch { /* 回退路径不因清理失败中断 */ }
                mfStream = null;
                try { stream?.Dispose(); } catch { /* 同上 */ }
                stream = null;

                // 回退到整段落地：这是最早真正播出来过的那条路，代价是要等下载完。
                // **原画不走这条**：原片可能几 GB，整段落地等于起播前先下完，比直接判失败更糟。
                try
                {
                    if (IsOriginalUrl(url))
                    {
                        throw new InvalidOperationException("原画不支持整段落地回退");
                    }

                    tempPath = await HttpRangeStream.DownloadToTempFileAsync(url);
                    media = MediaSource.CreateFromUri(new Uri(tempPath));
                    loadKind = "整段落地";
                }
                catch (Exception fileFailure)
                {
                    if (version == _loadVersion)
                    {
                        OnError("range: " + rangeFailure.Message + " | file: " + fileFailure.Message);
                    }

                    return;
                }
            }

        }

        if (version != _loadVersion || _tornDown)
        {
            // 已被后续装载取代（或页面已拆），这条作废。
            // 它还没挂到播放器上，可以当场松：源物 + 分段流的 1MB 工作缓冲一起归还，不用进待葬队列。
            DeleteTempFile(tempPath);
            try
            {
                media?.Dispose();
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 作废装载的源物释放抛了 " + ex.GetType().Name + " · " + ex.Message);
            }

            if (mfStream is not null)
            {
                try
                {
                    mfStream.Dispose();
                }
                catch (Exception ex)
                {
                    MfLog.Write("app: 作废装载的流包装释放抛了 " + ex.GetType().Name + " · " + ex.Message);
                }
            }

            if (stream is not null)
            {
                try
                {
                    stream.Dispose();
                }
                catch (Exception ex)
                {
                    MfLog.Write("app: 作废装载的流释放抛了 " + ex.GetType().Name + " · " + ex.Message);
                }
            }

            return;
        }

        MediaSource? previous = _media;
        IRandomAccessStream? previousMfStream = _mfStream;
        HttpRangeStream? previousStream = _stream;
        string? previousTemp = _tempPath;
        _media = media;
        _mfStream = mfStream;
        _stream = stream;
        _tempPath = tempPath;
        _stayPaused = stayPaused;   // 暂停着换的档：交给 Playing 那一档收尾（位置跳完再停画面）
        MfLog.Write($"{RoleTag()} load: 源就绪 {Environment.TickCount64 - loadStarted}ms · {loadKind} · {UrlStub(url)}");
        MfLog.Write($"{RoleTag()} app: Play " + UrlStub(url));
        // 软解档：MF 实验后端要复用这条已 PrimeAsync 的 Range 流（自己发 http 会 403），
        // Range 失败时的整段落地文件则作为本地兜底地址；libVLC 两条都不用，仍吃原 url。
        // 对照实验：默认走的还是直接覆盖 Mf.Source。开着 WDY_MEM_DETACH 时先摘旧拓扑，
        // 旧源物仍进待葬队列延后 Dispose，不碰「当场关源会炸 RO_E_CLOSED」那条红线。
        if (DetachBeforeOpen && !ownFetch)
        {
            _player.Detach();
            MfLog.Write("load: 换源前拆旧拓扑（WDY_MEM_DETACH）");
        }

        // 手动 SMTC 路线：卡片由 SystemMediaSession 的专用宿主统一发布，与本播放器无关。
        // 这里照常把源给 Mf；不包 MediaPlaybackItem 显示属性（自动集成已全关，设了也没用）。
        // 候场页连音轨都不建：否则它的 WASAPI 会话被音量 0 压住，前台实例会跟着没声。
        // 播放意图随装载一次带下去（计划 §2.1）：候场=装载即暂停，不再“先播再停”。
        StagePlayIntent intent = _standby ? StagePlayIntent.Standby
            : stayPaused ? StagePlayIntent.Paused
            : StagePlayIntent.Play;
        bool forceReload = _forceReloadNext;
        _forceReloadNext = false;
        _player.SetAudioEnabled(!_standby);
        if (_player.Software)
        {
            // 倍速是会话级属性：在解暂停前把当前用户值写进去，起播就不会先按 1x 跑一拍
            // （计划 §3.3）。MF 档仍在 Playing 那一拍由 ApplyRate 收尾。
            _player.PlaybackSession.PlaybackRate = Math.Clamp(_rate, SpeedMin, SpeedMax);
        }

        _player.SetB2LiteShadowUrl(PickShadowUrl(url));
                _player.Open(media, url, stream, tempPath, startSeconds: resume, intent: intent, forceReload: forceReload, cacheKey: ItemId);

        if (_player.Software)
        {
            // mpv 的暂停由 per-file pause=yes 落实，不会再有 Playing 那一拍来收尾。
            // 不清这笔账的话，用户点播放会被 _stayPaused 又按回去（计划 §2.2 的意图口径）。
            _stayPaused = false;
        }

        // 新源这才真正换上播放器。此前旧源在装载途中抛的 Playing 会把加载圈提前收掉
        // （快速划时几乎每轮都有，日志 `状态 Playing · 0.8s · 装载中`），那一发不能当揭幕依据。
        // 不在这里主动 RequestReveal：新源自己的 Opening→Playing 会再收一次灯，那才是可信的；
        // 万一没来，3 秒超时兜底也会接住。
        // mpv 例外：Open 只是下发 loadfile，此时还可能 Present 上一条残留的旧帧；
        // 源就绪要等它的 FirstFrame（file-loaded 之后真正出帧）再由 OnMediaOpened 置真。
        _curtainSourceReady = !_player.Software;
        MfLog.Write("幕布: 源就绪"
            + (_player.Software ? "（mpv 等首帧）" : string.Empty)
            + " · " + UrlStub(url));

        // 期限从"源落下"起算：装载自己花掉的网络时间不该吃掉这一跳的窗口
        _resumeDeadlineMs = Environment.TickCount64 + ResumeDeadlineMs;
        ApplyResumeSeek("Source 落下");   // 跳点最早的一次机会；管线不认还有 MediaOpened 与 Playing 两次
        if (intent == StagePlayIntent.Play)
        {
            // 候场/保持暂停的装载由 per-file 选项停住，不能再补一发 Play 把意图改回起播。
            _player.Play();
        }

        // 上一条现在才真正松手：按延后收尸的规矩处理（线程池上关管线、删落地文件）
        Retire(previous, previousMfStream, previousStream, previousTemp);

        // 诊断时间线：每换一条记一行内存读数，配合 VS 快照判断坡从第几条起爬
        int corpses;
        lock (_corpseGate)
        {
            corpses = _corpses.Count;
        }

        MfLog.Write($"app: 换台后内存 " + MemNote() + (_player.CacheNote()) + $" · 待葬 {corpses}");
    }

    /// <summary>
    /// 换下来的播放源进待葬队列。UI 线程只做这一下入队；到点后的 Dispose 在线程池上跑（见 <see cref="ReapLoopAsync"/>）。
    /// 不 Dispose 会叠管线、当场 Dispose 会炸 RO_E_CLOSED——延后 + 异步是这两个约束之间的落点。
    /// </summary>
    private void Retire(MediaSource? source, IRandomAccessStream? mfStream, HttpRangeStream? stream, string? tempPath)
    {
        if (source is null && mfStream is null && stream is null && tempPath is null)
        {
            return;
        }

        lock (_corpseGate)
        {
            EnqueueCorpse(new Corpse
            {
                Source = source,
                MfStream = mfStream,
                Stream = stream,
                Temp = tempPath,
                RetiredMs = Environment.TickCount64,
            });
        }
    }

    /// <summary>入队并按需起收尸线程。调用方必须已持有 <see cref="_corpseGate"/>。</summary>
    private void EnqueueCorpse(Corpse corpse)
    {
        _corpses.Enqueue(corpse);
        if (_reaper is null)
        {
            _reaper = Task.Run(ReapLoopAsync);
        }
    }

    /// <summary>
    /// 松开一具上的一条引用。任何一层抛异常都只记一行，后面几层照旧走——
    /// 原来只 try 了 source.Dispose()，一层炸了整条链就断在那儿。
    /// </summary>
    private static bool TryRelease(string what, Action? release)
    {
        if (release is null)
        {
            return true;
        }

        try
        {
            release();
            return true;
        }
        catch (ObjectDisposedException)
        {
            // 已被 MediaSource.Dispose() 级联释放：目的达到了，不算失败。
            // 不这么认的话，每具都会走「转 UI → 重试 3 次 → 放弃」，日志刷屏还看不出真相。
            return true;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // WinRT 适配器重复关源报 RO_E_CLOSED 一类，同上按"已经关掉了"处理
            return true;
        }
        catch (Exception ex)
        {
            MfLog.Write($"app: 收尸 {what} 释放抛了 {ex.GetType().Name} · {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 按序松开整条链：先关源（MF 停读），再关 WinRT 流适配器，最后关我们自己的分段流。
    /// 三层都幂等（HttpRangeStream 有 _released 保护，RCW 的 Dispose 也是），重试时重复调无副作用。
    /// </summary>
    private static bool ReleaseCorpse(Corpse corpse)
    {
        bool ok = true;
        ok &= TryRelease("源物", corpse.Source is null ? null : corpse.Source.Dispose);
        ok &= TryRelease("流包装", corpse.MfStream is null ? null : corpse.MfStream.Dispose);
        ok &= TryRelease("分段流", corpse.Stream is null ? null : corpse.Stream.Dispose);
        return ok;
    }

    /// <summary>
    /// Dispose 之后源是不是真的落到 Closed。实测（<c>tools/SourceStateProbe</c>）：Dispose 同步生效，
    /// 调用返回时 State 已经是 Closed。把它记进日志，用来证明「显式释放确实落地」，
    /// 而不是只关掉了一个托管壳——反过来，如果这一列长期是 0，就说明释放没真正发生。
    /// </summary>
    private static bool IsClosedAfterRelease(MediaSource? source)
    {
        if (source is null)
        {
            return false;
        }

        try
        {
            return source.State == MediaSourceState.Closed;
        }
        catch
        {
            // RCW 已经彻底废掉、连状态都读不出来：释放目的达到了，按已关闭算
            return true;
        }
    }

    /// <summary>
    /// 收尸循环：睡 500ms 看一眼队头，到期就连 Dispose 带删落地文件一起做——全程线程池，不占 UI。
    /// 队列空了自己退场（在锁里置空，和 Retire 的"空就起"配成一对，不留真空窗口）。
    /// 释放失败不再丢尸体：转 UI 兜底一次，仍失败就重试入队（最多 <see cref="MaxReapRetries"/> 轮）。
    /// </summary>
    private async Task ReapLoopAsync()
    {
        while (true)
        {
            await Task.Delay(100).ConfigureAwait(false);

            long now = Environment.TickCount64;
            var due = new List<Corpse>();
            long minWait = long.MaxValue, maxWait = 0;
            lock (_corpseGate)
            {
                while (_corpses.Count > 0 && now - _corpses.Peek().RetiredMs >= SourceReapDelayMs)
                {
                    Corpse corpse = _corpses.Dequeue();
                    long waited = now - corpse.RetiredMs;
                    minWait = Math.Min(minWait, waited);
                    maxWait = Math.Max(maxWait, waited);
                    due.Add(corpse);
                }
            }

            if (due.Count == 0)
            {
                lock (_corpseGate)
                {
                    if (_corpses.Count == 0)
                    {
                        _reaper = null;
                        return;
                    }
                }

                continue;
            }

            int sources = 0, wrappers = 0, streams = 0, retries = 0, closedConfirmed = 0;
            foreach (Corpse corpse in due)
            {
                if (ReleaseCorpse(corpse))
                {
                    sources += corpse.Source is null ? 0 : 1;
                    wrappers += corpse.MfStream is null ? 0 : 1;
                    streams += corpse.Stream is null ? 0 : 1;
                    closedConfirmed += IsClosedAfterRelease(corpse.Source) ? 1 : 0;
                    DeleteTempFile(corpse.Temp);
                    continue;
                }

                // 线程池上多半是线程亲和问题：整具转回 UI 再试一次，别的层也一起重来（都幂等）。
                // 原来 UI 兜底再失败就只写一行日志把这具永久丢了，那才是会线性累积的口子。
                void RetryOrDrop()
                {
                    lock (_corpseGate)
                    {
                        if (++corpse.Retries <= MaxReapRetries)
                        {
                            corpse.RetiredMs = Environment.TickCount64;
                            EnqueueCorpse(corpse);
                        }
                        else
                        {
                            MfLog.Write($"app: 收尸放弃一具（重试 {MaxReapRetries} 轮仍失败）"
                                + $" · 源 {corpse.Source is not null} · 包装 {corpse.MfStream is not null}");
                        }
                    }
                }

                bool posted = _ui.TryEnqueue(() =>
                {
                    if (ReleaseCorpse(corpse))
                    {
                        DeleteTempFile(corpse.Temp);
                        return;
                    }

                    RetryOrDrop();
                });

                if (!posted)
                {
                    RetryOrDrop();   // 窗口正在关，UI 队列不收了：别把尸体就这么丢了
                }

                retries++;
            }

            MfLog.Write($"app: 收尸 {due.Count} 具（待 {minWait}~{maxWait}ms · 确认关闭 {closedConfirmed}）后内存 " + MemNote()
                + $" · 显式释放 源{sources} 包装{wrappers} 流{streams} · 转UI {retries}");
        }
    }

    // ===== 媒体事件（已转回 UI 线程） =====

    /// <summary>媒体开出来了（时长/自然尺寸就绪）。</summary>
    private void OnMediaOpened()
    {
        if (_tornDown)
        {
            return;
        }

        // 快速连划时上一发的首帧事件可能排在当前装载之后才到；它带的是旧 URL，
        // 拿它揭当前这层幕就会露出上一条。URL 对不上直接丢掉。
        if (_player.Software
            && (_player.HasPresentedFrame(_playing) != true
                || !string.Equals(_player.OpenedUrl, _playing, StringComparison.Ordinal)))
        {
            MfLog.Write("幕布: 忽略迟到的首帧 · 事件 " + UrlStub(_player.OpenedUrl) + " · 当前 " + UrlStub(_playing));
            return;
        }

        using var measured = StageSwitchTrace.Current?.Measure("stage.media-opened", StageFrame.TraceSinkId) ?? default;
        _firstFrameTickMs = Environment.TickCount64;
        StageSwitchTrace.Mark("stage.first-frame", StageFrame.TraceSinkId,
            data: $"standby={(_standby ? 1 : 0)} url={UrlStub(_playing)}");
        var session = _player.PlaybackSession;
        MfLog.Write($"{PageTag()} MediaOpened 总长 {session.NaturalDuration.TotalSeconds:F1}s · 画面 {session.NaturalVideoWidth}x{session.NaturalVideoHeight}");

        // 硬解管线占多少，MF 不对外暴露；按"宽高 × 1.5(NV12) × 8 张"估一个量级（1080p≈25MB，4K≈100MB）。
        // 只用来把 anon 抬到正确量级，让缓存知道该让位，不参与任何精确判断。
        AccountStageEstimate((int)session.NaturalVideoWidth, (int)session.NaturalVideoHeight);

        // 软解模式下画布由 vmem 的 OnFormat 按真实帧尺寸建，不在这里按 session 的自然尺寸猜
        // 媒体开出来 = 可以跳了：换档那条路的第二次机会（管线咽掉的那一跳在这里补上）
        _resumeMediaOpened = true;
        ApplyResumeSeek("MediaOpened");

        // 装载的账在 MediaOpened 就基本定了（_playing 早在 LoadAsync 开局就落了）：档位那几行在这里先对一次，
        // Playing 那一档不一定会再走到（换档就是这种情况），脸上不能一直空着
        SyncQualityMenu();

        // 当前播放流换了（切清晰度/换条）：详情页若正开着就重摊那两枚规格标签。
        // 页面停在详情档时没有别的事件会来，不补这一拍会一直留着上一条流的分辨率/码率。
        if (_sidePage == SidePage.Detail)
        {
            RefreshDetailPage();
        }

        // 压缩方式 / 音频两行：等首帧落地再探，别跟播放器抢首块带宽；只认 _playing 这条真在播的地址
        StartMediaProbe(_playing, video: true);

        // mpv 的首帧事件（FirstFrame）现在才代表新文件第一帧真的上屏了：
        // 换条时先开闸再揭幕，避免把上一条残留的最后一帧当成新画面放出来。
        if (_player.Software && _curtainOn)
        {
            _curtainSourceReady = true;
            MfLog.Write("幕布: 首帧落地 · " + UrlStub(_playing));
            RequestReveal();
        }
    }

    /// <summary>
    /// 起一发容器头探测（mp4 视频轨 + 音轨 / 图文 BGM 的 mp3 帧头，见 <see cref="MediaProbe"/>）。
    /// 结果只认发起那一刻的 url：换条或换歌会 cancel 上一发，晚到的旧包不许盖到新条上。
    /// <paramref name="video"/> 为 true 时「压缩方式」行走解析中转圈；图文 BGM 只解音频。
    /// </summary>
    private void StartMediaProbe(string url, bool video)
    {
        _mediaCts?.Cancel();
        _mediaCts?.Dispose();
        _mediaCts = null;
        _audioInfo = string.Empty;
        _videoCodecInfo = string.Empty;
        _videoCodecBusy = false;

        if (url.Length == 0 || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            if (_sidePage == SidePage.Detail)
            {
                RefreshDetailPage();
            }

            return;
        }

        _videoCodecBusy = video;
        if (_sidePage == SidePage.Detail)
        {
            RefreshDetailPage();   // 先把「压缩方式」那一行换成解析中的转圈
        }

        var cts = new CancellationTokenSource();
        _mediaCts = cts;
        _ = Task.Run(async () =>
        {
            MediaProbe.Details details;
            try
            {
                details = await MediaProbe.DescribeAsync(url, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 媒体参数解析失败 " + ex.GetType().Name + " · " + ex.Message);
                _ui.TryEnqueue(() =>
                {
                    if (_tornDown || !ReferenceEquals(cts, _mediaCts) || cts.IsCancellationRequested)
                    {
                        return;
                    }

                    _videoCodecBusy = false;
                    if (_sidePage == SidePage.Detail)
                    {
                        RefreshDetailPage();
                    }
                });
                return;
            }

            _ui.TryEnqueue(() =>
            {
                if (_tornDown || !ReferenceEquals(cts, _mediaCts) || cts.IsCancellationRequested)
                {
                    return;
                }

                _videoCodecBusy = false;
                _audioInfo = details.Audio;
                _videoCodecInfo = details.Video;
                if (_sidePage == SidePage.Detail)
                {
                    RefreshDetailPage();
                }
            });
        }, cts.Token);
    }

    /// <summary>收掉在飞的那一发（换条/拆台），免得旧结果回来盖住新条。</summary>
    private void CancelMediaProbe()
    {
        _mediaCts?.Cancel();
        _mediaCts?.Dispose();
        _mediaCts = null;
        _audioInfo = string.Empty;
        _videoCodecInfo = string.Empty;
        _videoCodecBusy = false;
        CancelOriginalSizeProbe();
    }

    /// <summary>收掉原画体积那一发（换条/拆台），并清掉账——下一条件不许继承上一条的体积。</summary>
    private void CancelOriginalSizeProbe()
    {
        _originalSizeCts?.Cancel();
        _originalSizeCts?.Dispose();
        _originalSizeCts = null;
        _originalBytes = 0;
        _originalSizeUrl = string.Empty;
        _originalSizeText = string.Empty;
    }

    /// <summary>
    /// 把画面接到 <see cref="_resumeTarget"/> 上（0 = 这一发从零起播）。装载的每个节点各来一次：
    /// Source 落下、MediaOpened、第一次 Playing——状态事件是连着来的，"换档重装"不一定再走到 Playing 那一档，
    /// 只在那一处跳的话，用户看到的就是"换了档又从零开始"。跳没跳成由 250ms 那一拍认账（见 <see cref="SettleResume"/>）。
    /// </summary>
    private void ApplyResumeSeek(string why)
    {
        if (_tornDown || _resumeTarget <= 0 || Environment.TickCount64 > _resumeDeadlineMs)
        {
            return;
        }

        if (_player.Software)
        {
            // mpv 的落点随 loadfile 的 start= 一次带下去（计划 §2.2）。这里再补 seek 会和
            // per-file start 打架、多一次缓冲；真正没落地由后端补一次受代次保护的 seek。
            return;
        }

        var session = _player.PlaybackSession;
        if (!session.CanSeek)
        {
            MfLog.Write($"app: 回跳 {_resumeTarget:F1}s（{why}）先放着 · 还跳不了");
            return;
        }

        try
        {
            session.Position = TimeSpan.FromSeconds(_resumeTarget);
            MfLog.Write($"app: 回跳 {_resumeTarget:F1}s（{why}）");
        }
        catch (Exception ex)
        {
            MfLog.Write($"app: 回跳 {_resumeTarget:F1}s（{why}）失败：{ex.GetType().Name} · {ex.Message}");
        }
    }

    /// <summary>
    /// 那一跳到底落没落地，250ms 那一拍认一次：这一发的媒体开出来之后、播放点进到跳点跟前就销账
    /// （这一刻起续播表按新位置记账）；过期还没落地也销账——不销的话续播表会被一直拦着不记，
    /// 后面的换档就接不上真位置了。落地那一下必须认这一发的 MediaOpened：换档时老流那边排队的
    /// 一跳也可能落到位，别把那一跳当成跳成了。
    /// </summary>
    private void SettleResume(double seconds)
    {
        if (_resumeTarget <= 0)
        {
            return;
        }

        if (_resumeMediaOpened && seconds >= _resumeTarget - ResumeLandedSlackSeconds)
        {
            MfLog.Write($"app: 回跳到位 {seconds:F1}s");
            _resumeTarget = 0;
        }
        else if (Environment.TickCount64 > _resumeDeadlineMs)
        {
            MfLog.Write($"app: 回跳没落地（过期，现在 {seconds:F1}s）");
            _resumeTarget = 0;
        }
    }

    /// <summary>播放状态变了：Playing 那一档里做起播收尾（续播跳点、倍速、候场即停）。</summary>
    private void OnPlaybackState()
    {
        if (_tornDown)
        {
            return;
        }

        MediaPlaybackState state = _player.PlaybackSession.PlaybackState;
        using var measured = StageSwitchTrace.Current?.Measure("stage.state-ui", StageFrame.TraceSinkId,
            data: $"state={state} standby={(_standby ? 1 : 0)}") ?? default;
        SyncDanmakuMotion();   // 暂停把在飞的弹幕按住、恢复再放开——弹幕跟视频时间走

        // 操作中心卡片的播放/暂停图标跟着状态变。暂停时刷表停了，得在这里补一发。
        SystemMediaSession.UpdateStatus(_player, state);

        // 状态是修"换档/换台跟不上"时唯一的现场记录：掉帧的、卡 loading 的、跳点落不地的，都从这几行看出来
        MfLog.Write($"{PageTag()} 状态 {state} · {_player.PlaybackSession.Position.TotalSeconds:F1}s · {(_opening ? "装载中" : "在放")}");

        if (state == MediaPlaybackState.Playing)
        {
            // 播完归零后，换台/候场轮换会让旧会话迟到一发 Playing，位置还停在末尾。
            // 实测：20:11:22.966 归零，20:11:25.324 同一条又抛 Playing · 600.7s/600s；
            // 若在这里解掉 _ended 闸，250ms 刷表会把刚归零的进度条用 session.Position
            // 再写回末尾——表现就是“连播切换时进度条没归位”。
            // 真正的新起播在 LoadAsync/LoopBack 里已清 _ended，这里拦的只会是迟到事件。
            // 只挡“解闸”这一步；候场 Pause 等收尾照常走（迟到的候场流仍必须停住）。
            var session = _player.PlaybackSession;
            double tailPos = session.Position.TotalSeconds;
            double tailTotal = session.NaturalDuration.TotalSeconds;
            bool staleTail = _ended && tailTotal > 0 && tailPos >= tailTotal - 1.0;

            // 真正重新起播了：解除播完时的刷表锁（LoopBack/LoadAsync 也会清，
            // 这里兜住从候场恢复、换清晰度等不经过 LoadAsync 的起播路径）。
            if (!staleTail)
            {
                _ended = false;
            }
            else
            {
                MfLog.Write($"{PageTag()} 状态 Playing 迟到末尾 {tailPos:F1}/{tailTotal:F1}s · 不解刷表闸");
            }

            // 候场：媒体开出来、首帧解好就停住。这一步必须放在 _opening 判断之前——
            // libVLC 缓冲恢复会重复抛 Playing，那时 _opening 已是 false，下面那条
            // 「!_opening → return」会把候场流放过去：它便一直解码、一直占着 aout，
            // 还周期性把音量压成 0（§41：软解播放一会没音频）。
            if (_standby)
            {
                // 候场这条是幕外的：它的加载圈没有任何人看得见，留着只会变成"上台后还挂着一枚圈"的隐患。
                // 这里必须显式收灯——下面的 `_opening` 收尾在 return 之后，走不到。
                SetLoading(false);

                if (_player.Software)
                {
                    // mpv 候场是 pause=yes,aid=no 装进来的（计划 §2.1）：不会走到 Playing，
                    // 也就没有“先播一截再补停”这一步。真走到这里也不能补 Pause——
                    // 那会把正在升台的新前台按停。
                    return;
                }

                _player.Pause();

                // 看过的那条要把画面停在续播点，而不是 0 秒首帧；下面 Playing 档的
                // ApplyResumeSeek 会被这个 return 跳过，所以这里补一次。
                ApplyResumeSeek("候场");
                return;
            }

            // 不管是新装载落地，还是从暂停/候场恢复：250ms 刷表这一拍都必须活着。
            // 它被 Paused 停过表，这里不拉回来就是"进度条有概率不动"——恢复播放永远会走到这一档。
            _transport.Start();

            // 候场转上台：这条才是现在在放的，抢过卡片发布权并把这条的元数据发出去。
            // （OnInfoChanged 在我们还是候场时被闸门挡掉了，这里有气口补一发。）
            if (!_opening)
            {
                PushSystemMedia();
            }

            if (!_opening)
            {
                // 暂停后续播：不该把续播点、倍速这些"起播时才做一次"的事再走一遍
                SetLoading(false);
                StageError.Visibility = Visibility.Collapsed;   // 真放起来了：之前那句"取不到数据"收掉
                UpdatePlayPauseGlyph();
                RefreshTransport();
                return;
            }

            _opening = false;
            SetLoading(false);
            if (_loadStartedMs > 0)
            {
                // 用户真正等的是这一段：装载起 → 首次 Playing（音频一般也在这前后出声）
                MfLog.Write($"{PageTag()} 起播 {Environment.TickCount64 - _loadStartedMs}ms（装载起 → Playing）");
            }

            UpdatePlayPauseGlyph();
            ApplyRate();

            // "正在放"到这一刻才算数：下拉框的选中行（与档位表）都以它为准——
            // 首条视频那一下同步发生在 _playing 落下来之前，这里不补一次，脸上就是空的
            SyncQualityMenu();

            // 续播/换档那一跳的最后一次机会：Source 落下与 MediaOpened 已经各试过一回
            ApplyResumeSeek("Playing");

            // 暂停着换的清晰度：位置已经跳到位，把画面停住——用户按过暂停，换档之后还得是暂停
            if (_stayPaused)
            {
                _stayPaused = false;
                _player.Pause();
            }

            return;
        }

        if (state == MediaPlaybackState.Opening || state == MediaPlaybackState.Buffering)
        {
            SetLoading(true);
            return;
        }

        // Paused / None：停表；装载中撞上就收掉加载提示（别把转圈亮到下一帧）
        ReportPlayProgress(ItemId, force: true);
        _transport.Stop();
        UpdatePlayPauseGlyph();
        if (_opening)
        {
            _opening = false;
            SetLoading(false);
        }
    }

    private void OnEndReached()
    {
        if (_tornDown || _ended)
        {
            return;
        }

        // 播完这一拍先锁住刷新：Ended 事件与 250ms 刷表可能同一帧排队，
        // 后者会把 ProgressSlider 从刚清零的 0 再写回末尾。
        _ended = true;
        _opening = false;
        _transport.Stop();
        SetLoading(false);
        UpdatePlayPauseGlyph();   // 结束后底栏/中间播放键都回到“可重播”

        // 候场那条也可能播到底（短视频），它不是场上的：不推列表，也不循环（停在那儿等上场）
        if (!IsLoaded || _standby)
        {
            return;
        }

        // 播完这一条：先把完整进度记上，再交给宿主换下一条/回卷。
        ReportPlayProgress(ItemId, force: true, atEnd: true);

        // 播完就把续播账归零：连播换台时不能让下一条按末尾续播，
        // 非连播回卷时也不能让同一地址下次装载又跳到末尾。
        ResetResumePoint(_playing);

        // 播完这一拍再对齐一次共享设置：页面缓存/绑定回灌都可能让 _autoPlay
        // 停在构造时的默认值，不能让播放行为跟着旧镜像走。
        SyncAutoPlayFromSettings();
        if (_autoPlay)
        {
            // 连播换台前先把画面上的进度条归零；宿主随后推列表换下一条。
            ResetEndedProgress();
            Ended?.Invoke(this, EventArgs.Empty);   // 连播：交给宿主推列表，换下一条
            return;
        }

        LoopBack();
    }

    /// <summary>
    /// 媒体自己播到结尾时，进度条还停在总时长上；换条/回卷前先把进度条与时间字归零。
    /// 只动显示，不碰续播账（<see cref="ResetResumePoint"/> 单独负责）。
    /// </summary>
    private void ResetEndedProgress()
    {
        if (_tornDown)
        {
            return;
        }

        ProgressSlider.Value = 0;
        double total = _player.PlaybackSession.NaturalDuration.TotalSeconds;
        TimeLabel.Text = total > 0
            ? FormatTime(0) + " / " + FormatTime(total)
            : FormatTime(0);
        MfLog.Write("app: 播完进度归零 " + UrlStub(_playing));
    }

    /// <summary>
    /// 没开连播时播到底：回到 0 秒接着放（单条循环）——用户点名的行为，别停在最后一帧。
    /// 弹幕跟着回卷：<see cref="SeekDanmaku"/> 把在飞的对回视频钟、游标重新摆到开头，
    /// 之后按 0 重新吐。续播表从这一拍起按新位置记——和用户自己把进度条拖回开头是同一条路。
    /// </summary>
    private void LoopBack()
    {
        MfLog.Write("app: 播完循环 " + UrlStub(_playing));
        _ended = false;
        _resumeTarget = 0;
        _player.PlaybackSession.Position = TimeSpan.Zero;
        ResetEndedProgress();
        SeekDanmaku(0);
        _transport.Start();
        _player.Play();
    }

    private void OnMediaFailed(MediaPlayerFailedEventArgs e)
    {
        OnError(e.Error + " · " + e.ErrorMessage);
    }

    /// <summary>播不出来：原文上屏（装载阶段的失败才报，后面偶发的一律吞掉）。</summary>
    private void OnError(string detail)
    {
        if (_tornDown)
        {
            return;
        }

        _transport.Stop();
        if (!_opening)
        {
            return;
        }

        _opening = false;
        _curtainSourceReady = true;   // 装载失败：错误层要露出来，别让幕布一直盖着
        SetLoading(false);
        MfLog.Write("app: 播不出 " + UrlStub(_playing) + " —— " + detail);

        // 原画失败只影响本条：记下这条视频别再试原画，然后按回退档重装一次（不改盘上的 QualityKey）。
        // 原画是原始上传文件，失败原因多是节点/大文件，回退到普通转码档基本都能放出来。
        string itemId = ItemId ?? string.Empty;
        if (IsPlayingOriginal() && itemId.Length > 0 && _originalBlockedFor != itemId)
        {
            _originalBlockedFor = itemId;
            MfLog.Write("app: 原画播不出，本条回退 · " + UrlStub(_playing));
            Toast("原画播放失败，已切回普通画质");
            ApplyQuality();
            return;
        }

        StageError.Text = "MediaPlayer 播不出这条：" + detail;
        StageError.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 把当前这条推给 Windows 操作中心的媒体卡片。幕外候场那条不动——否则两条页面
    /// 乒乓时会来回抢卡片。谁在放谁调 <see cref="SystemMediaSession.SetActive"/> 拿发布权。
    /// </summary>
    private void PushSystemMedia()
    {
        if (_standby || _tornDown)
        {
            return;
        }

        try
        {
            SystemMediaSession.SetActive(_player, _ui);
            SystemMediaSession.Publish(_player, Desc, Author, Cover);
            SystemMediaSession.UpdateStatus(_player, _player.PlaybackSession.PlaybackState);
        }
        catch (Exception ex)
        {
            MfLog.Write("smtc: 舞台推送抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>250ms 一拍：读播放会话的秒数刷滑块和时间，顺带记下续播点、回收身后的块。</summary>
    private void RefreshTransport()
    {
        if (_tornDown || _ended)
        {
            return;
        }

        var trace = StageSwitchTrace.Current;
        using var measured = trace?.Measure("stage.transport-ui", StageFrame.TraceSinkId) ?? default;
        var session = _player.PlaybackSession;
        double total = session.NaturalDuration.TotalSeconds;
        if (total > 0)
        {
            ProgressSlider.Maximum = total;
        }

        double seconds = session.Position.TotalSeconds;
        if (double.IsNaN(seconds))
        {
            return;
        }

        using (trace?.Measure("stage.danmaku-ui", StageFrame.TraceSinkId) ?? default)
        {
            PumpDanmaku(seconds);
        }
        SettleResume(seconds);

        // 播放中按 15s 节流补进度；切台/暂停另有强制上报。
        ReportPlayProgress(ItemId, force: false);

        // 跳点还没落地的那几拍先不记账：这会儿 seconds 是"从零起步"的那点秒数，记下去就把换档前的真进度盖掉了
        if (_playing.Length > 0 && seconds > 0 && _resumeTarget <= 0)
        {
            // 新地址入表在这里：超上限就从最早那条开始回收，不让这两张表无限攒
            RememberProgress(_playing, seconds, total);

            if (total > 0)
            {
                // 播放点往前走了：身后的块该让位了。这笔记账自带锁、不碰 UI，直接丢线程池
                string url = _playing;
                _ = Task.Run(() => MediaCache.FreeBehind(url, seconds, total));
            }
        }

        if (!_scrubbing)
        {
            ProgressSlider.Value = seconds;
        }

        UpdateTimeLabel();

        // 操作中心卡片的进度条跟着走。UpdateTimeline 内有"当前发布者"闸门，
        // 候场那条的刷表不会把正在播的那张卡拽回去。
        try
        {
            SystemMediaSession.UpdateTimeline(_player, session.Position, session.NaturalDuration);
        }
        catch (Exception ex)
        {
            MfLog.Write("smtc: 时间轴推送抛了 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>
    /// 把当前播放位置发给官方的 <c>play/progress</c>。只对真实视频条生效（图文/文章跳过），
    /// 非强制路径按 <see cref="PlayProgressIntervalMs"/> 节流；切条/暂停/拆台走 force。
    /// </summary>
    private void ReportPlayProgress(string? itemId, bool force, bool atEnd = false)
    {
        if (_tornDown || _standby || _opening || string.IsNullOrEmpty(itemId) || !Douyin.Attached)
        {
            return;
        }

        if (_playing.Length == 0 || _playing.StartsWith(ImageScheme, StringComparison.Ordinal) || IsArticleSource(_playing))
        {
            return;
        }

        if (!Douyin.Feed.IsLoggedIn || Douyin.Feed.LoginVerified == false)
        {
            return;
        }

        var session = _player.PlaybackSession;
        double total = session.NaturalDuration.TotalSeconds;
        double seconds = session.Position.TotalSeconds;
        if (!(total > 0.5) && DurationMs > 0)
        {
            total = DurationMs / 1000.0;
        }

        if (atEnd && total > 0)
        {
            seconds = total;
        }

        if (!(total > 0.5) || double.IsNaN(seconds) || seconds <= 0)
        {
            return;
        }

        long durationMs = (long)Math.Round(total * 1000);
        long progressMs = (long)Math.Round(Math.Clamp(seconds, 0, total) * 1000);
        if (durationMs <= 0)
        {
            return;
        }

        long now = Environment.TickCount64;
        bool same = string.Equals(itemId, _lastPlayProgressItemId, StringComparison.Ordinal);
        if (!force && same && now - _lastPlayProgressSentMs < PlayProgressIntervalMs)
        {
            return;
        }

        if (!force && same && Math.Abs(progressMs - _lastPlayProgressValue) < 1000)
        {
            return;
        }

        _lastPlayProgressSentMs = now;
        _lastPlayProgressItemId = itemId;
        _lastPlayProgressValue = progressMs;
        string id = itemId;
        _ = Task.Run(async () =>
        {
            try
            {
                (bool ok, string note) = await Douyin.Feed.PlayProgressAsync(id, durationMs, progressMs, CancellationToken.None);
                if (!ok)
                {
                    MfLog.Write($"app: 进度没记上 {id} · {note}");
                }
            }
            catch (Exception ex)
            {
                MfLog.Write("app: 进度上报抛了 " + ex.GetType().Name + " · " + ex.Message);
            }
        });
    }

    /// <summary>
    /// 把"这条地址看到第几秒"记进续播表（两张表自己设了上限，超了从最早那条回收）。
    /// 250ms 那一拍与换清晰度转场共用：换档前先按**新地址**记一笔，LoadAsync 才能把 seek 落点预取好。
    /// </summary>
    private void RememberProgress(string url, double seconds, double total)
    {
        if (!_progress.ContainsKey(url))
        {
            _seenOrder.Enqueue(url);
            while (_seenOrder.Count > SeenCap)
            {
                string oldest = _seenOrder.Dequeue();
                _progress.Remove(oldest);
                _duration.Remove(oldest);
            }
        }

        _progress[url] = seconds;
        if (total > 0)
        {
            _duration[url] = total;
        }
    }

    /// <summary>
    /// 这条播到底了：续播点归零。只改账不动画面——离场那页保持尾帧，新地址自己从零起播。
    /// 不归零的话续播表停在总时长上，下次再轮到这一条（往上滚回去、或者列表里重复出现）时
    /// LoadAsync 会按它跳到末尾，落到位又是一发 Ended：连播开着就成了自动跳过，像这条没播过。
    /// 这里不摘键而是置零：<see cref="RememberProgress"/> 按 ContainsKey 判"新地址"入队，
    /// 摘了下次再看会重复入队，白白吃掉 <see cref="SeenCap"/> 的名额。
    /// </summary>
    private void ResetResumePoint(string url)
    {
        if (url.Length > 0 && _progress.ContainsKey(url))
        {
            _progress[url] = 0;
        }
    }

    /// <summary>这条在本会话被赞过 / 收藏过（刻度条那两档色吃它）。两本账都在会话内、按视频 id。</summary>
    public static bool IsLikedInSession(string id) => _likedVideos.Contains(id);

    public static bool IsCollectedInSession(string id) => _collectedVideos.Contains(id);

    /// <summary>这条在不在本会话的稍后再看账里（按钮亮灭与外部读取共用）。</summary>
    public static bool IsWatchLaterInSession(string id) => _watchLaterVideos.Contains(id);

    /// <summary>「稍后再看」列表读回来时把 id 记进本会话账：从那一页点开的视频，按钮一上来就是亮的。</summary>
    public static void MarkWatchLaterInSession(IEnumerable<string> ids)
    {
        foreach (string id in ids)
        {
            if (id.Length > 0)
            {
                _watchLaterVideos.Add(id);
            }
        }
    }

    /// <summary>
    /// 使用账本：按墙钟累计实际播放时长。倍速按实际耗时算；暂停、缓冲、幕外候场都不记。
    /// 主播放器在放视频，或图文帖的 BGM 在放，都算“在看”（图文没有可读的视频进度，BGM 就是它的在场信号）。
    /// 小窗接管画面时主窗口这边跳开，避免同一条被两边各记一遍（小窗自己记，见 MiniPlayerWindow.Refresh）。
    /// </summary>
    private void AccumulateWatchTime()
    {
        bool active = !_tornDown
            && !_standby
            && _miniWindow is null
            && (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing
                || _bgm.PlaybackSession.PlaybackState == MediaPlaybackState.Playing);

        if (!active)
        {
            _watchLastMs = 0;   // 停过一段：下次起播重新取基准，别把暂停的空档记进去
            return;
        }

        long now = Environment.TickCount64;
        if (_watchLastMs == 0)
        {
            _watchLastMs = now;
            return;
        }

        long delta = now - _watchLastMs;
        _watchLastMs = now;
        if (delta <= 0)
        {
            return;
        }

        // UI 被长任务卡住时别把整段停顿都算成观看；正常一拍就是 1 秒上下
        if (delta > 5000)
        {
            delta = 5000;
        }

        UsageStore.AddWatch(TimeSpan.FromMilliseconds(delta));
    }

    // ===== 传输控制 =====

    private void UpdatePlayPauseGlyph()
    {
        // 播完后 native 的 State 会回到 None、旧会话有时还会迟到一发 Playing；
        // _ended 为 true 时一律按“可播放/可重播”显示，别让脸和实际状态打两套。
        PlayPauseIcon.Glyph = !_ended && _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing
            ? PauseGlyph
            : PlayGlyph;
        SyncCenterPlay();
    }

    /// <summary>
    /// 画面正中的播放键：只在"真视频停着"时亮——候场、图文/文章、装载中、出错、拆台都不算。
    /// 这是纯视图状态，XAML 经 BoolToVisibility 绑 <see cref="ShowCenterPlay"/>，不在这里戳按钮的脸。
    /// </summary>
    private void SyncCenterPlay()
    {
        bool video = !_tornDown
            && !_standby
            && !_opening
            && _player.Source is not null
            && _playing.Length > 0
            && !IsArticleSource(_playing)
            && !_playing.StartsWith(ImageScheme, StringComparison.Ordinal)
            && ImageGallery.Visibility == Visibility.Collapsed
            && ArticleView.Visibility == Visibility.Collapsed
            && StageError.Visibility == Visibility.Collapsed;
        ShowCenterPlay = video && (_ended || _player.PlaybackSession.PlaybackState == MediaPlaybackState.Paused);
    }

    private void OnPlayPauseClick(object sender, RoutedEventArgs e) => TogglePlayPause();

    private void OnCenterPlayClick(object sender, RoutedEventArgs e) => TogglePlayPause();

    /// <summary>弹层挂在独立顶层、不跟着主窗根元素的运行期主题翻，开一次补一次（算法在 App.ApplyFlyoutTheme）。</summary>
    private void ThemeRefresh_Opened(object sender, object e) => App.ApplyFlyoutTheme(sender, e);
}
