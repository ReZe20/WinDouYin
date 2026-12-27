#if !HAS_UNO
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinDouYin.Contracts;

namespace WinDouYin.Service;

/// <summary>
/// 聊天消息 → Windows 通知中心（Toast）。整份只在 WinUI 档编译：Uno/Skia 档没有 AppNotificationManager。
/// <para>
/// 通道用 Windows App SDK 的 <c>Microsoft.Windows.AppNotifications</c>，不是旧的
/// <c>Windows.UI.Notifications.ToastNotificationManager</c>：本工程 <c>WindowsPackageType=None</c>
/// 没有包身份，旧 API 要手工注册 AUMID + 开始菜单快捷方式 + 自写 COM activator；而 WASDK 对未打包应用
/// 由 <c>Register()</c> 自动完成隐式 AUMID 与 COM 服务器注册，<c>Package.appxmanifest</c> 一行都不用动。
/// </para>
/// <para>
/// 两条数据源都在这里：① 全局订阅 <c>IDouyinFeed.ImMessagePushed</c>（与 MessagesPanel 那条并存，
/// 事件是多播，面板收起/窗口藏托盘也收得到）；② 定时比对 <c>NoticeUnread</c> 拿互动通知增量。
/// 互动通知**故意不拉 NoticeList**：取数层拉列表那一发会把服务端未读标成已读，用户还没看就被清账；
/// 所以只按分组计数做聚合文案。
/// </para>
/// <para>
/// 推送与轮询都在后台线程，<c>ImMessagePushed</c> 契约就写明后台抬。这里不碰任何 UI 集合，
/// 只从 <see cref="NotificationState"/> 读无锁状态；需要动窗口的激活回调一律经 DispatcherQueue 回 UI 线程。
/// </para>
/// </summary>
internal static class DesktopNotificationService
{
    private const string ChatGroup = "WinDouYinChat";
    private const string NoticeGroup = "WinDouYinNotice";
    private const string ReplyInputId = "reply";
    private const string ActionOpen = "open";
    private const string ActionReply = "reply";
    private const string ActionRead = "read";
    private const string ActionOpenNotices = "open-notices";

    private static readonly TimeSpan NoticePollInterval = TimeSpan.FromSeconds(60);
    private static readonly object Gate = new();
    private static readonly HttpClient AvatarHttp = new() { Timeout = TimeSpan.FromSeconds(2) };
    private static readonly Queue<long> ShownServerIds = new();
    private static readonly HashSet<long> ShownServerIdSet = [];

    /// <summary>串行「撤旧 Toast → 弹新 Toast」：两发交错会把刚弹出来的那枚又撤掉。</summary>
    private static readonly SemaphoreSlim ShowGate = new(1, 1);
    private static readonly Dictionary<int, int> LastNoticeGroups = [];
    private static readonly Dictionary<int, string> NoticeGroupNames = new()
    {
        [2] = "评论",
        [3] = "赞",
        [401] = "新粉丝",
        [601] = "提到我",
        [700] = "弹幕赞",
    };

    private static readonly string AvatarDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "notify-avatars");

    /// <summary>图片消息转码后的小 JPEG：Toast 只稳认 png/jpg/svg，且图片有体积/尺寸上限。</summary>
    private static readonly string PhotoDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin", "notify-images");

    /// <summary>
    /// 取高清图的顺序，按「分辨率够用 / 体积最小」排：large 576×768 只要 21.8KB，
    /// medium 320×427 11.5KB，origin 4096×3072 却要 4.23MB —— 只当最后兜底。
    /// </summary>
    private static readonly string[] HighResTemplates = ["large_url_list", "medium_url_list", "origin_url_list"];

    private static DispatcherQueue? _uiQueue;
    private static IDouyinFeed? _wiredFeed;
    private static System.Threading.Timer? _noticeTimer;
    private static bool _registered;
    private static int _noticePolling;
    private static int _lastNoticeTotal = -1;
    private static bool _lastEnabled = true;
    private static string _lastAccountUid = string.Empty;
    private static string? _pendingConversationId;

    /// <summary>启动时在 UI 线程上调一次：注册激活回调、挂推送、起互动通知轮询。</summary>
    public static void Initialize()
    {
        _uiQueue = DispatcherQueue.GetForCurrentThread();

        // 注册失败一律只记日志：管理员权限下 Show 会静默失败、系统通知也可能被策略关掉，
        // 不能让一条通知把启动链带走。
        try
        {
            if (!_registered)
            {
                AppNotificationManager manager = AppNotificationManager.Default;
                // 先挂事件再 Register：反序会让进程存活时的点击落到另一个新进程里（官方明确写了次序）
                manager.NotificationInvoked -= OnNotificationInvoked;
                manager.NotificationInvoked += OnNotificationInvoked;

                // 未打包应用默认拿 exe 名当通知来源名；这个重载把显示名与图标钉成自己的。
                // 图标来自 Assets，发布包若不带就退回无参重载（功能不受影响）。
                string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Square44x44Logo.scale-200.png");
                if (File.Exists(iconPath))
                {
                    try
                    {
                        manager.Register("WinDouYin", new Uri(iconPath));
                    }
                    catch
                    {
                        manager.Register();
                    }
                }
                else
                {
                    manager.Register();
                }

                _registered = true;
                App.Log("桌面通知：AppNotificationManager 已注册");
            }
        }
        catch (Exception ex)
        {
            App.Log("桌面通知：注册失败（通知不可用）" + ex.GetType().Name + " · " + ex.Message);
        }

        WireFeed();
        // 运行期热切换取数后端后，推送事件要摘旧门面、挂新门面（WireFeed 内部按实例对账）。
        Douyin.FeedChanged -= WireFeed;
        Douyin.FeedChanged += WireFeed;
        StartNoticePoller();
    }

    /// <summary>
    /// 退出时调：释放 COM 服务器，好让「进程已经没了还去点旧通知」能冷启动新实例。
    /// 这里只 Unregister，不 Close 任何窗口——托盘菜单那扇常驻窗碰一下就会踩 VS 诊断 tap。
    /// </summary>
    public static void Shutdown()
    {
        _noticeTimer?.Dispose();
        _noticeTimer = null;
        Douyin.FeedChanged -= WireFeed;

        lock (Gate)
        {
            if (_wiredFeed is not null)
            {
                _wiredFeed.ImMessagePushed -= OnImMessagePushed;
                _wiredFeed = null;
            }
        }

        if (!_registered)
        {
            return;
        }

        _registered = false;
        try
        {
            AppNotificationManager.Default.Unregister();
            App.Log("桌面通知：已注销");
        }
        catch (Exception ex)
        {
            App.Log("桌面通知：注销失败 " + ex.GetType().Name);
        }
    }

    /// <summary>
    /// 冷启动时通知回调可能比主窗构造还早，那一次的会话 id 先存在这儿；
    /// OnLaunched 末尾再消费一次。不做单实例（方案 A）：不引入 AppInstance 重定向，
    /// 但「进程活着点通知 → 精确定位」这条主路径是完整的。
    /// </summary>
    public static void FlushPending()
    {
        string? cid = Interlocked.Exchange(ref _pendingConversationId, null);
        if (cid is null)
        {
            return;
        }

        if (!DispatchToUi(() =>
            {
                if (App.Shell is MainWindow mw)
                {
                    _ = mw.OpenConversationByIdAsync(cid);
                }
            }))
        {
            Volatile.Write(ref _pendingConversationId, cid);
        }
    }

    // ── 数据源接线 ──────────────────────────────────────────────

    /// <summary>按门面实例对账，与 MessagesPanel.WirePush 同口径：换过实现就重挂，不重复订阅。</summary>
    private static void WireFeed()
    {
        IDouyinFeed feed;
        try
        {
            feed = Douyin.Feed;
        }
        catch
        {
            return;
        }

        lock (Gate)
        {
            if (ReferenceEquals(_wiredFeed, feed))
            {
                return;
            }

            if (_wiredFeed is not null)
            {
                _wiredFeed.ImMessagePushed -= OnImMessagePushed;
            }

            _wiredFeed = feed;
            feed.ImMessagePushed += OnImMessagePushed;
        }
    }

    private static void StartNoticePoller()
    {
        if (_noticeTimer is not null)
        {
            return;
        }

        // 互动通知没有推送长连接，只能比对未读计数。首拍延后 20s 等登录就绪，
        // 之后 60s 一拍；不拉列表，免得把用户还没看的未读标成已读。
        _noticeTimer = new System.Threading.Timer(
            static _ => _ = PollNoticesAsync(), null, TimeSpan.FromSeconds(20), NoticePollInterval);
    }

    private static void OnImMessagePushed(ImMessage message) => _ = HandlePushedAsync(message);

    private static async Task HandlePushedAsync(ImMessage message)
    {
        try
        {
            bool show = ShouldNotify(message);
            // 一行诊断：图片这类富媒体推送到底有没有到通知服务，看 type 与正文长度就知道。
            App.Log($"桌面通知：私信推送 type={message.MessageType} 正文={message.Content.Length}B " +
                    $"自己={message.IsMine} → {(show ? "弹出" : "静默")}");
            if (!show)
            {
                return;
            }

            // 会话列表是 2 分钟进程内缓存；首次私信可能还没有这一行，找不到才强制重拉一发。
            ImConversation? conversation = await FindConversationAsync(message.ConversationId, force: false)
                ?? await FindConversationAsync(message.ConversationId, force: true);

            // 设置→消息「通知显示消息内容」关掉时：标题退回「新私信」，摘要留空（Toast 自己会写
            // 「收到一条新消息」），头像与图片也不去取——否则内容还是从 AV/主图里漏出去了。
            bool showPreview = App.Settings.MessageNotificationPreview;
            bool isPhoto = IsPhotoMessage(message.MessageType);

            string title = !showPreview || string.IsNullOrWhiteSpace(conversation?.Title)
                ? "新私信"
                : conversation!.Title;

            string preview = string.Empty;
            if (showPreview)
            {
                try
                {
                    preview = Douyin.Feed.ImPreview(message);
                }
                catch
                {
                    preview = string.Empty;
                }

                // 空正文的富媒体推送：ImPreview 那一发没有正文可摘，按类型补 "[图片]/[视频]/[语音]"。
                if (string.IsNullOrWhiteSpace(preview))
                {
                    try
                    {
                        preview = Douyin.Feed.ImTypeLabel(message.MessageType);
                    }
                    catch
                    {
                        // 兜不住就交给 Toast 里的「收到一条新消息」
                    }
                }
            }

            string? avatar = showPreview ? await EnsureAvatarAsync(conversation?.AvatarUrl) : null;
            string? photo = showPreview && isPhoto
                ? await ResolveChatPhotoAsync(message, conversation)
                : null;
            if (showPreview && isPhoto)
            {
                App.Log(photo is null ? "桌面通知：图片未取到，退回文字" : "桌面通知：图片已落盘");
            }

            await ShowChatAsync(
                conversation?.Id ?? message.ConversationId, title,
                showPreview ? OneLine(preview) : string.Empty, avatar, photo);
        }
        catch (Exception ex)
        {
            App.Log("桌面通知：私信处理失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private static bool ShouldNotify(ImMessage message)
    {
        if (!NotificationState.Enabled || message.IsMine)
        {
            return false;
        }

        // 正看着这个会话且窗口在前台：应用内本来就有新消息，不必再往系统里弹一条。
        if (NotificationState.WindowActive &&
            string.Equals(NotificationState.OpenConversationId, message.ConversationId, StringComparison.Ordinal))
        {
            return false;
        }

        // 长连接重连会补推，同一条 server id 只弹一次（账本限量 64 条）。
        return message.ServerId == 0 || RememberShown(message.ServerId);
    }

    private static bool RememberShown(long serverId)
    {
        lock (Gate)
        {
            if (!ShownServerIdSet.Add(serverId))
            {
                return false;
            }

            ShownServerIds.Enqueue(serverId);
            while (ShownServerIds.Count > 64)
            {
                ShownServerIdSet.Remove(ShownServerIds.Dequeue());
            }

            return true;
        }
    }

    private static async Task<ImConversation?> FindConversationAsync(string id, bool force)
    {
        ImConversation? found = null;
        try
        {
            IReadOnlyList<ImConversation> list = await Douyin.Feed.ImConversationsAsync(force, CancellationToken.None);
            foreach (ImConversation conversation in list)
            {
                if (string.Equals(conversation.Id, id, StringComparison.Ordinal))
                {
                    found = conversation;
                    break;
                }
            }
        }
        catch
        {
            // 取不到会话只影响昵称/头像，摘要仍然能弹
        }

        // init 包对 1:1 私聊不带真名/头像，真资料在后台 EnrichConversationsAsync 里补
        // （冷启动实测要 16.5 秒），通知等不到那一拍，标题就落成占位、左侧没有头像。
        // 本地会话快照整库加密（ImDbSecurity），里面存着上次补齐的真值：按 id 补空位，
        // 远端有真值仍以远端为准，只把缺的那一格吃回来。
        if (found is null || PlaceholderOf(found.Title) || string.IsNullOrWhiteSpace(found.AvatarUrl))
        {
            ImConversation? cached = await Task.Run(() =>
            {
                foreach (ImConversation c in ImConversationStore.Load())
                {
                    if (string.Equals(c.Id, id, StringComparison.Ordinal))
                    {
                        return c;
                    }
                }

                return null;
            });

            if (cached is not null)
            {
                if (found is null)
                {
                    found = cached;
                }
                else
                {
                    found = found with
                    {
                        Title = PlaceholderOf(found.Title) ? cached.Title : found.Title,
                        Nickname = string.IsNullOrWhiteSpace(found.Nickname) ? cached.Nickname : found.Nickname,
                        AvatarUrl = string.IsNullOrWhiteSpace(found.AvatarUrl) ? cached.AvatarUrl : found.AvatarUrl,
                    };
                }

                App.Log("桌面通知：会话身份取自本地加密快照（init 包缺真名/头像）");
            }
        }

        return found;
    }

    /// <summary>init 包对缺名私聊兜的占位，遇到它才算「缺真名」。</summary>
    private static bool PlaceholderOf(string title) =>
        string.IsNullOrWhiteSpace(title) || title == "抖音用户";

    // ── 图片消息：把报文里的图落成 Toast 能吃的本地文件 ──────────

    /// <summary>只有普通图片走取图；91/92 是闪照/闪视频，本来就是看完即焚，别把内容留进操作中心。</summary>
    private static bool IsPhotoMessage(int type) => type is 2 or 12 or 27;

    /// <summary>
    /// 找一张能在通知主图位显示的本地文件；取不到返回 null，<see cref="ShowChatAsync"/> 就退回纯文字 Toast。
    /// <para>
    /// 推送常常只带类型不带正文（见 <c>ImPushProto</c> 的空正文放行），先回读最新一页历史按 server id
    /// 把正文补齐。取图**高清优先**：<c>resource_url.large_url_list</c> + <c>skey</c> 走
    /// <see cref="ImImageCache.ResolveBytesAsync"/> 下载并解 AES-256-GCM（缓存里也是密文）。2026-11-09 拿真实报文实测过四档：
    /// <c>large</c> 密文 21.8KB / 解出 576×768 WebP、<c>medium</c> 11.5KB / 320×427、
    /// <c>origin</c> 4.23MB / 4096×3072、正文 <c>inline_pic</c> 只有 160×213。
    /// 主图位 364×180，large 已经绰绰有余，没必要下 4MB 原图；inline_pic 只当兜底（放大就糊）。
    /// </para>
    /// <para>结果经 WIC 等比缩到 720px 内、重编码成 JPEG 再落盘：Toast 的图片只稳认
    /// png/jpg/svg，且有体积/尺寸上限，4MB+/4096px 直接喂会被系统丢掉。</para>
    /// </summary>
    private static async Task<string?> ResolveChatPhotoAsync(ImMessage message, ImConversation? conversation)
    {
        // 取图不许拖住通知：整条链共用 3 秒预算，超时就退回低清缩略图。
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            string content = message.Content;
            if (!HasPhotoData(content) && conversation is not null)
            {
                content = await ContentFromHistoryAsync(message, conversation, budget.Token);
            }

            if (!HasPhotoData(content))
            {
                return null;
            }

            using JsonDocument doc = JsonDocument.Parse(content);
            JsonElement root = doc.RootElement;

            // 低清兜底先算好但不 return：只有高清全失败才用它。
            string? lowRes = null;
            string? rawFallback = null;
            string inline = JsonStr(root, "inline_pic");
            if (inline.Length > 0)
            {
                byte[]? thumb = FromBase64(inline);
                if (thumb is { Length: > 0 })
                {
                    string key = HashName(inline);
                    lowRes = await ReencodeForToastAsync(thumb, key);
                    string ext = ExtOf(thumb);
                    if (ext.Length > 0)
                    {
                        rawFallback = WritePhoto(Path.Combine(PhotoDir, key + ext), thumb);
                    }
                }
            }

            // ① 高清优先：large → medium → origin，同一把 skey 解 AES-256-GCM。
            // 试过把 .image 模板换成 .jpeg 让图床直接转明文 JPEG：签名绑了模板，一律 403，别再走。
            if (root.TryGetProperty("resource_url", out JsonElement resource))
            {
                string skey = JsonStr(resource, "skey");
                if (ImImageCrypto.HasKey(skey))
                {
                    // 内容 md5 只用来给缓存去重（同一张图换了 skey 也只占一份密文）。
                    string md5 = JsonStr(resource, "md5");
                    if (md5.Length == 0)
                    {
                        md5 = JsonStr(root, "md5");
                    }

                    foreach (string name in HighResTemplates)
                    {
                        if (budget.IsCancellationRequested)
                        {
                            break;
                        }

                        string url = FirstUrl(resource, name);
                        if (url.Length == 0)
                        {
                            continue;
                        }

                        byte[]? plain = await ImImageCache.ResolveBytesAsync(url, skey, budget.Token, md5);
                        if (plain is null)
                        {
                            continue;
                        }

                        string? jpeg = await ReencodeForToastAsync(
                            plain, HashName(url + "|" + skey));
                        if (jpeg is not null)
                        {
                            App.Log("桌面通知：高清图取自 " + name);
                            return jpeg;
                        }
                    }
                }
            }

            // ② 高清全没取到：正文里的 160×213 明文缩略图，糊但至少有图。
            if (lowRes is not null)
            {
                App.Log("桌面通知：退回低清 inline_pic");
                return lowRes;
            }

            // ③ 连缩略图都转不了码，把原格式交给系统碰运气（解不开只会丢图，正文照常显示）
            if (rawFallback is not null)
            {
                App.Log("桌面通知：图片取自原格式缩略图（未转码）");
            }

            return rawFallback;
        }
        catch (OperationCanceledException)
        {
            // 3 秒预算用完：不要为了一张图把通知拖没
        }
        catch (Exception ex)
        {
            App.Log("桌面通知：取图失败 " + ex.GetType().Name + " · " + ex.Message);
        }

        return null;
    }

    /// <summary>正文里有没有可取的图数据。推送那发常常是空串，用它判断是否要回读历史。</summary>
    private static bool HasPhotoData(string content)
    {
        if (content.Length < 16)
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(content);
            JsonElement root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   (root.TryGetProperty("inline_pic", out _) || root.TryGetProperty("resource_url", out _));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 推送只带类型不带正文时，回读最新一页历史把正文补齐。先按 server id 精确找，
    /// 找不到再退到这一页里最新一条带图的（推送与历史的 server id 偶尔对不上）。
    /// 只是读一页消息，不改已读位。
    /// </summary>
    private static async Task<string> ContentFromHistoryAsync(
        ImMessage message, ImConversation conversation, CancellationToken ct)
    {
        try
        {
            // 首页游标照 MessagesViewModel.LoadChatPageAsync 的口径：传 0 会翻不到最新一页。
            // 会话列表是 2 分钟缓存，LastSortUs 可能还停在推送之前，所以再拿「现在」兜个底，
            // 免得刚到的那条图刚好被游标挡在页外。
            long nowUs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
            long before = conversation.LastSortUs > 0
                ? Math.Max(conversation.LastSortUs + 10_000, nowUs)
                : nowUs;
            ImMessagePage page = await Douyin.Feed.ImMessagesAsync(conversation, before, ct);
            foreach (ImMessage item in page.Items)
            {
                if (item.ServerId == message.ServerId && HasPhotoData(item.Content))
                {
                    return item.Content;
                }
            }

            for (int i = page.Items.Count - 1; i >= 0; i--)
            {
                if (IsPhotoMessage(page.Items[i].MessageType) && HasPhotoData(page.Items[i].Content))
                {
                    return page.Items[i].Content;
                }
            }
        }
        catch (Exception ex)
        {
            App.Log("桌面通知：补读图片正文失败 " + ex.GetType().Name);
        }

        return string.Empty;
    }

    /// <summary>
    /// WIC 等比缩到 720px 内重编码成 JPEG。照 <c>MfStageControl.CommentReencodeJpegAsync</c> 那套
    /// <c>GetPixelDataAsync + SetPixelData</c> 走，不用 SoftwareBitmap（WinUI 3 这版上不稳，且
    /// BGRA/RGBA 会跟平台字节序变）。解不开（多半是缺 WebP 扩展）就返回 null 交给下一层兜底。
    /// </summary>
    private static async Task<string?> ReencodeForToastAsync(byte[] bytes, string key)
    {
        if (bytes.Length == 0)
        {
            return null;
        }

        string path = Path.Combine(PhotoDir, key + ".jpg");
        if (File.Exists(path) && new FileInfo(path).Length > 0)
        {
            return path;
        }

        try
        {
            using InMemoryRandomAccessStream src = new();
            await src.WriteAsync(bytes.AsBuffer());
            src.Seek(0);
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(src);
            uint w = decoder.PixelWidth;
            uint h = decoder.PixelHeight;
            if (w == 0 || h == 0)
            {
                return null;
            }

            double scale = Math.Min(1d, 720d / Math.Max(w, h));
            uint nw = Math.Max(1u, (uint)Math.Round(w * scale));
            uint nh = Math.Max(1u, (uint)Math.Round(h * scale));
            var transform = new BitmapTransform
            {
                ScaledWidth = nw,
                ScaledHeight = nh,
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            PixelDataProvider pixels = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Rgba8, BitmapAlphaMode.Ignore, transform,
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);

            using InMemoryRandomAccessStream dst = new();
            BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, dst);
            encoder.SetPixelData(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Ignore,
                nw, nh, 96, 96, pixels.DetachPixelData());
            await encoder.FlushAsync();

            dst.Seek(0);
            using var reader = new DataReader(dst.GetInputStreamAt(0));
            await reader.LoadAsync((uint)dst.Size);
            byte[] jpeg = new byte[dst.Size];
            reader.ReadBytes(jpeg);

            // 超了上限系统只会把图丢掉，不如自己先认账退回文字
            return jpeg.Length == 0 || jpeg.Length > 900_000 ? null : WritePhoto(path, jpeg);
        }
        catch (Exception ex)
        {
            App.Log("桌面通知：图片转码失败 " + ex.GetType().Name);
            return null;
        }
    }

    /// <summary>先写临时文件再原子改名：UI 侧取图和通知取图可能同一拍撞到同一枚缓存键。</summary>
    private static string? WritePhoto(string path, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(PhotoDir);
            string tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
            return path;
        }
        catch (Exception ex)
        {
            App.Log("桌面通知：图片落盘失败 " + ex.GetType().Name);
            return File.Exists(path) && new FileInfo(path).Length > 0 ? path : null;
        }
    }

    private static string JsonStr(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object &&
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;

    private static string FirstUrl(JsonElement resource, string name)
    {
        if (resource.ValueKind == JsonValueKind.Object &&
            resource.TryGetProperty(name, out JsonElement list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                string url = item.GetString() ?? string.Empty;
                if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    return url;
                }
            }
        }

        return string.Empty;
    }

    /// <summary>JSON 里的 \n 转义解出来是真换行，Convert.FromBase64String 会忽略空白。</summary>
    private static byte[]? FromBase64(string text)
    {
        try
        {
            return Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string ExtOf(byte[] b) =>
        b.Length >= 12 && b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F'
            && b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P'
            ? ".webp"
            : b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8
                ? ".jpg"
                : b.Length >= 4 && b[0] == 0x89 && b[1] == (byte)'P'
                    ? ".png"
                    : string.Empty;

    // ── Toast 构建 ──────────────────────────────────────────────

    private static async Task ShowChatAsync(string cid, string title, string preview, string? avatarPath, string? photoPath)
    {
        string tag = TagOf(cid);
        await ShowGate.WaitAsync();
        try
        {
            // 同 Tag 直接 Show 是「替换」：旧通知一旦已经收进操作中心，Windows 只把内容换掉、
            // 不再弹一次窗，用户看到的就是「这条消息没通知」（同一会话的第二条最明显）。
            // 先撤掉该会话上一枚，再 Show 一枚全新的：每条消息都有弹窗，操作中心里又只留一枚。
            try
            {
                await AppNotificationManager.Default.RemoveByTagAndGroupAsync(tag, ChatGroup);
            }
            catch (Exception ex)
            {
                App.Log("桌面通知：撤旧通知失败 " + ex.GetType().Name);
            }

            try
            {
                AppNotificationManager.Default.Show(BuildChatToast(cid, tag, title, preview, avatarPath, photoPath));
            }
            catch (Exception ex) when (photoPath is not null)
            {
                // 万一系统不接受这张图（格式/体积），别让一枚图把整条通知带走：去掉主图重发一次。
                App.Log("桌面通知：带图弹出失败，退回文字 " + ex.GetType().Name);
                AppNotificationManager.Default.Show(BuildChatToast(cid, tag, title, preview, avatarPath, null));
            }
        }
        catch (Exception ex)
        {
            App.Log("桌面通知：弹出失败 " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            ShowGate.Release();
        }
    }

    private static AppNotification BuildChatToast(
        string cid, string tag, string title, string preview, string? avatarPath, string? photoPath)
    {
        AppNotificationBuilder builder = new AppNotificationBuilder()
            .AddArgument("action", ActionOpen)
            .AddArgument("cid", cid)
            .AddText(title)
            .AddText(preview.Length > 0 ? preview : "收到一条新消息")
            .AddTextBox(ReplyInputId, "输入回复内容", "快速回复")
            .AddButton(new AppNotificationButton("发送")
                .SetInputId(ReplyInputId)
                .AddArgument("action", ActionReply)
                .AddArgument("cid", cid))
            .AddButton(new AppNotificationButton("标记已读")
                .AddArgument("action", ActionRead)
                .AddArgument("cid", cid))
            .SetTag(tag)
            .SetGroup(ChatGroup)
            // 用户在打游戏时别叮叮叮；进通知中心本身已经够醒目
            .MuteAudio();

        if (avatarPath is not null && File.Exists(avatarPath))
        {
            try
            {
                builder.SetAppLogoOverride(new Uri(avatarPath), AppNotificationImageCrop.Circle);
            }
            catch
            {
                // 头像格式系统不认就算了，主体照发
            }
        }

        if (photoPath is not null && File.Exists(photoPath))
        {
            try
            {
                // 主图（364×180，横幅与操作中心都露全宽）；与左侧那枚圆形头像不冲突，
                // 一个是 appLogoOverride 位、一个是 hero 位，同进 toast XML 的两格 image。
                builder.SetHeroImage(new Uri(photoPath), "图片消息");
            }
            catch (Exception ex)
            {
                App.Log("桌面通知：主图设置失败 " + ex.GetType().Name);
            }
        }

        return builder.BuildNotification();
    }

    private static void ShowNotice(string title, string body)
    {
        try
        {
            AppNotification notification = new AppNotificationBuilder()
                .AddArgument("action", ActionOpenNotices)
                .AddText(title)
                .AddText(body)
                .SetTag("notices")
                .SetGroup(NoticeGroup)
                .MuteAudio()
                .BuildNotification();
            AppNotificationManager.Default.Show(notification);
        }
        catch (Exception ex)
        {
            App.Log("桌面通知：互动通知弹出失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    /// <summary>Toast 的 tag 只吃安全字符；cid 里的怪符号换成下划线，不影响按会话去重。</summary>
    private static string TagOf(string cid)
    {
        var sb = new StringBuilder("chat-", 70);
        foreach (char ch in cid)
        {
            if (sb.Length >= 70)
            {
                break;
            }

            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
        }

        return sb.ToString();
    }

    private static string OneLine(string text)
    {
        string flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= 120 ? flat : flat[..120] + "…";
    }

    /// <summary>
    /// 头像落到本地再喂给 Toast：远程 http 图片由系统去取，未打包应用上不稳定，
    /// 落到 %LOCALAPPDATA% 缓存一次之后就只是 File.Exists，不拖慢推送。
    /// </summary>
    private static async Task<string?> EnsureAvatarAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
             !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(AvatarDir);
            string path = Path.Combine(AvatarDir, HashName(url) + ".jpg");
            if (File.Exists(path) && new FileInfo(path).Length > 0)
            {
                return path;
            }

            byte[] bytes = await AvatarHttp.GetByteArrayAsync(url);
            if (bytes.Length == 0 || bytes.Length > 1_000_000)
            {
                return null;
            }

            File.WriteAllBytes(path, bytes);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private static string HashName(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    // ── 互动通知轮询 ────────────────────────────────────────────

    private static async Task PollNoticesAsync()
    {
        if (Interlocked.Exchange(ref _noticePolling, 1) != 0)
        {
            return;
        }

        try
        {
            WireFeed();
            bool enabled = NotificationState.Enabled;
            if (!enabled)
            {
                // 开关刚关掉就把基线作废：重新打开时首拍只记数不弹，
                // 否则关掉期间攒下的旧增量会在开回来那一拍一口气弹出来。
                if (_lastEnabled)
                {
                    _lastEnabled = false;
                    _lastNoticeTotal = -1;
                }

                return;
            }

            _lastEnabled = true;
            if (!Douyin.Feed.IsLoggedIn)
            {
                return;
            }

            // 切号要把基线作废，否则新号一上来就把上一号的未读差当成「新消息」弹一遍
            string uid = Douyin.Feed.CurrentAccountUid;
            if (!string.Equals(uid, _lastAccountUid, StringComparison.Ordinal))
            {
                _lastAccountUid = uid;
                _lastNoticeTotal = -1;
                lock (Gate)
                {
                    LastNoticeGroups.Clear();
                }
            }

            NoticeUnread unread = await Douyin.Feed.NoticeUnreadAsync(CancellationToken.None);
            int total = unread.Total;
            string body = DescribeDelta(unread);
            bool hasNew = _lastNoticeTotal >= 0 && total > _lastNoticeTotal;
            _lastNoticeTotal = total;
            SnapshotGroups(unread);

            if (!hasNew || body.Length == 0)
            {
                return;
            }

            if (NotificationState.WindowActive && NotificationState.NoticesVisible)
            {
                return;
            }

            ShowNotice("新的互动消息", body);
        }
        catch
        {
            // 轮询失败静默：下一拍再来，不打扰用户
        }
        finally
        {
            Volatile.Write(ref _noticePolling, 0);
        }
    }

    private static string DescribeDelta(NoticeUnread unread)
    {
        if (_lastNoticeTotal < 0)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        lock (Gate)
        {
            foreach (NoticeGroupCount group in unread.Groups)
            {
                if (!NoticeGroupNames.TryGetValue(group.Group, out string? name))
                {
                    continue;
                }

                LastNoticeGroups.TryGetValue(group.Group, out int before);
                int delta = group.Count - before;
                if (delta > 0)
                {
                    parts.Add(name + " +" + delta);
                }
            }
        }

        return parts.Count == 0 ? "有新的互动消息" : string.Join("、", parts);
    }

    private static void SnapshotGroups(NoticeUnread unread)
    {
        lock (Gate)
        {
            LastNoticeGroups.Clear();
            foreach (NoticeGroupCount group in unread.Groups)
            {
                LastNoticeGroups[group.Group] = group.Count;
            }
        }
    }

    // ── 点击激活 ────────────────────────────────────────────────

    /// <summary>
    /// 桌面应用会忽略 toast XML 里的 activationType="background"，所以通知体、快速回复、
    /// 标记已读三种点击全落在这一个回调里，由我们决定要不要把窗口叫醒。
    /// 回调在后台线程抬，动窗口的部分一律切回 UI 线程。
    /// </summary>
    private static void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        try
        {
            // 投影出来是 WinRT map（IDictionary / IReadOnlyDictionary 随 CsWinRT 版本变），
            // 这里只用到 TryGetValue，交给 var 免得被某个字典接口签名卡住。
            var arguments = args.Arguments;
            string action = arguments.TryGetValue("action", out string? value) ? value : ActionOpen;
            arguments.TryGetValue("cid", out string? cid);

            switch (action)
            {
                case ActionReply:
                    string text = args.UserInput.TryGetValue(ReplyInputId, out string? input)
                        ? input?.Trim() ?? string.Empty
                        : string.Empty;
                    if (text.Length > 0 && !string.IsNullOrEmpty(cid))
                    {
                        _ = ReplyAsync(cid, text);
                    }

                    return;

                case ActionRead:
                    if (!string.IsNullOrEmpty(cid))
                    {
                        _ = MarkReadAsync(cid);
                    }

                    return;

                case ActionOpenNotices:
                    DispatchToUi(static () =>
                    {
                        if (App.Shell is MainWindow mw)
                        {
                            mw.RestoreFromTray();
                            mw.ShowNotices();
                        }
                    });
                    return;

                default:
                    if (!string.IsNullOrEmpty(cid))
                    {
                        OpenConversation(cid);
                    }
                    else
                    {
                        DispatchToUi(static () => (App.Shell as MainWindow)?.RestoreFromTray());
                    }

                    return;
            }
        }
        catch (Exception ex)
        {
            App.Log("桌面通知：激活回调失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private static void OpenConversation(string cid)
    {
        bool queued = DispatchToUi(() =>
        {
            if (App.Shell is MainWindow mw)
            {
                Volatile.Write(ref _pendingConversationId, null);
                mw.RestoreFromTray();
                _ = mw.OpenConversationByIdAsync(cid);
            }
            else
            {
                // 冷启动：主窗还没构造出来，留给 FlushPending
                Volatile.Write(ref _pendingConversationId, cid);
            }
        });

        if (!queued)
        {
            Volatile.Write(ref _pendingConversationId, cid);
        }
    }

    private static async Task ReplyAsync(string cid, string text)
    {
        try
        {
            ImConversation? conversation = await FindConversationAsync(cid, force: false)
                ?? await FindConversationAsync(cid, force: true);
            if (conversation is null)
            {
                App.Log("桌面通知：快速回复找不到会话 " + cid);
                return;
            }

            (bool ok, _, string note) = await Douyin.Feed.ImSendTextAsync(conversation, text, CancellationToken.None);
            App.Log("桌面通知：快速回复 " + (ok ? "已发出" : note));
        }
        catch (Exception ex)
        {
            App.Log("桌面通知：快速回复失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private static async Task MarkReadAsync(string cid)
    {
        try
        {
            ImConversation? conversation = await FindConversationAsync(cid, force: false)
                ?? await FindConversationAsync(cid, force: true);
            if (conversation is null)
            {
                return;
            }

            (bool ok, string note) = await Douyin.Feed.ImMarkReadAsync(conversation, CancellationToken.None);
            App.Log("桌面通知：标记已读 " + (ok ? "成功" : note));
        }
        catch (Exception ex)
        {
            App.Log("桌面通知：标记已读失败 " + ex.GetType().Name + " · " + ex.Message);
        }
    }

    private static bool DispatchToUi(Action action)
    {
        DispatcherQueue? queue = _uiQueue;
        if (queue is null)
        {
            return false;
        }

        try
        {
            return queue.TryEnqueue(() => action());
        }
        catch
        {
            return false;
        }
    }
}
#endif
