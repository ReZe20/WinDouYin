using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI.Xaml;
using WinDouYin.Contracts;
using WinDouYin.Models;

namespace WinDouYin.Service;

// 索引落盘形状：顶层 internal，源生成器生成的代码同程序集可访问；
// 放进类里做 private 嵌套会报 CS0122 并连带 XAML 假错。
internal sealed class ShareAutoSaveLedgerEntry
{
    public string Id { get; set; } = string.Empty;

    public string ConversationId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public long At { get; set; }
}

internal sealed class ShareAutoSaveChatFolder
{
    public string ConversationId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string FolderName { get; set; } = string.Empty;
}

internal sealed class ShareAutoSaveLedger
{
    public int Version { get; set; } = 2;

    public List<ShareAutoSaveChatFolder> Chats { get; set; } = [];

    public List<ShareAutoSaveLedgerEntry> Items { get; set; } = [];
}

[JsonSerializable(typeof(ShareAutoSaveLedger))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class ShareAutoSaveJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 私信里分享的视频自动存到本机：收到别人的 / 自己发出去的分享卡按聊天开关与画质档落盘。
///
/// 形状：
/// · 触发只在"新消息"那一刻（实时推送 / 网络补洞新增），建行与历史重铺都不碰，避免重进会话重复下载。
/// · 按"会话 + video id"去重：同一视频发给不同聊天时各存一份，同一聊天内不重复存。
/// · 目录为"根目录 / 安全聊天名 / yyyy-MM-dd / 视频.mp4"；share-autosave.json 同时记录
///   会话到目录名的稳定映射，重名聊天用会话 ID 摘要区分。
/// · 串行队列（SemaphoreSlim 1）：同一时刻只跑一发，不抢播放/手动下载带宽。
/// · 异步链从 UI 线程起步（调用方都在 UI 线程）：DownloadTracker 与 Progress<DownloadTick> 都要求
///   UI 线程；取详情/下载本身是 await 异步 I/O，不阻塞界面。
/// · 取档复用 VideoQualitySet：选中档没有时按 QualityFallback 方向挑，图文/文章跳过。
/// · 落盘复用 DiskSave.UniquePath（绝不覆盖）+ HttpRangeStream（UA/Referer）
///   + DownloadTracker（顶栏进度那一行），与手动「下载」同一套。
/// · 按会话开关：收到侧看该会话是否在「保存收到的分享」清单里，发出侧看「保存发出的分享」清单；
///   画质/目录来自 AppSettingsVM。Uno 档（DiskSave.Supported=false）整段空转。
/// </summary>
public static class ShareAutoSaveService
{
    private const int CurrentLedgerVersion = 2;
    private const int MaxChatFolderLength = 40;
    private const string UnknownChatName = "未知会话";

    private static readonly string LedgerPath = Path.Combine(AppDataUsage.Root, "share-autosave.json");

    private static readonly HashSet<string> ReservedFolderNames = new(
    new string[]
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    }, StringComparer.OrdinalIgnoreCase);

    private static readonly object LedgerLoadGate = new();
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly ConcurrentDictionary<string, byte> Attempted = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> Confirmed = new(StringComparer.Ordinal);
    private static readonly Lazy<Task> SavedIndexWarmup = new(
        static () => Task.Run(EnsureSavedIndexLoaded),
        LazyThreadSafetyMode.ExecutionAndPublication);
    private static int _loaded;

    /// <summary>
    /// 一条分享视频真正落盘成功后触发；参数为会话 ID 与视频 ID。
    /// 调用链从 UI 线程起步且保留同步上下文，因此事件在 UI 线程上触发。
    /// </summary>
    public static event Action<string, string>? SavedCompleted;

    /// <summary>让聊天页在铺行前先等一次索引预热；后续调用直接返回已完成的任务。</summary>
    public static Task EnsureSavedIndexReadyAsync() => SavedIndexWarmup.Value;

    /// <summary>索引预热后，在内存里查某会话的某个视频是否已确认保存。</summary>
    public static bool IsVideoSaved(string conversationId, string videoId) =>
        conversationId.Length > 0
        && videoId.Length > 0
        && Confirmed.ContainsKey(SavedKey(conversationId, videoId));

    /// <summary>这些 message_type 是带 itemId 的视频分享卡（评论卡 105 也带 video id）。</summary>
    private static bool IsVideoShare(int messageType) => messageType is 8 or 77 or 105 or 110;

    /// <summary>
    /// 收到一条新消息时叫一声。先判开关/范围/类型，再从正文 JSON 取 itemId，入队。
    /// 调用方在 UI 线程，这里只做同步轻量判读与入队，取数/写盘都在后台。
    /// </summary>
    public static void OnMessage(ImMessage message)
    {
#if !HAS_UNO
        if (!IsVideoShare(message.MessageType)) return;

        var settings = ((App)Application.Current).ViewModel.AppSettingsVM;
        bool enabled = message.IsMine
            ? settings.IsShareAutoSaveOutgoingEnabled(message.ConversationId)
            : settings.IsShareAutoSaveIncomingEnabled(message.ConversationId);
        if (!enabled) return;

        string id = VideoIdOf(message.Content);
        if (id.Length == 0 || !Attempted.TryAdd(SavedKey(message.ConversationId, id), 0)) return;

        string title = TitleOf(message.Content);
        string chatTitle = ShareAutoSaveTitleOf(
            message.IsMine ? settings.ShareAutoSaveOutgoingChats : settings.ShareAutoSaveIncomingChats,
            message.ConversationId);
        string folder = ResolveFolder(settings.ShareAutoSaveFolder);
        _ = SaveAsync(
            message.ConversationId, chatTitle, id, title,
            settings.ShareAutoSaveQuality, folder, settings.QualityFallback, message.TimeMs);
#endif
    }

    /// <summary>
    /// 发出分享卡成功后叫一声（发出侧不能等推送回推，否则漏存）。
    /// 去重账保证推送回来那一下不会存第二份。
    /// </summary>
    public static void OnShared(
        string conversationId, string videoId, string title, string conversationTitle)
    {
#if !HAS_UNO
        if (videoId.Length == 0) return;

        var settings = ((App)Application.Current).ViewModel.AppSettingsVM;
        if (!settings.IsShareAutoSaveOutgoingEnabled(conversationId)) return;
        if (!Attempted.TryAdd(SavedKey(conversationId, videoId), 0)) return;

        string chatTitle = KnownChatTitle(conversationTitle);
        if (chatTitle.Length == 0)
        {
            chatTitle = ShareAutoSaveTitleOf(settings.ShareAutoSaveOutgoingChats, conversationId);
        }
        string folder = ResolveFolder(settings.ShareAutoSaveFolder);
        _ = SaveAsync(
            conversationId, chatTitle, videoId, title,
            settings.ShareAutoSaveQuality, folder, settings.QualityFallback,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
#endif
    }

    private static async Task SaveAsync(
        string conversationId, string chatTitle, string id, string title,
        string qualityKey, string rootFolder, string fallback, long timeMs)
    {
        await Gate.WaitAsync();
        try
        {
            ShareAutoSaveLedger ledger = await Task.Run(LoadLedgerForSave);
            if (LedgerHas(ledger, conversationId, id))
            {
                return;   // 上次运行已落盘成功，重启不重复
            }

            Contracts.VideoCard? card = await Douyin.Feed.VideoDetailAsync(id, CancellationToken.None);
            if (card is null || card.Play.Length == 0)
            {
                Attempted.TryRemove(SavedKey(conversationId, id), out _);
                App.Log("AUTOSAVE 取详情失败，跳过 " + id);
                return;
            }

            if (card.Play.StartsWith("imagepost://", StringComparison.Ordinal)
                || card.Play.StartsWith("article://", StringComparison.Ordinal))
            {
                App.Log("AUTOSAVE 图文/文章无单文件，跳过 " + id);
                return;
            }

            DownloadQualityOption? choice = Pick(card.Qualities, qualityKey, fallback);
            if (choice is null || choice.Url.Length == 0)
            {
                App.Log("AUTOSAVE 没有可用档位，跳过 " + id);
                return;
            }

            string dayFolder = DateFolderOf(timeMs);
            string path = await Task.Run(() =>
            {
                string resolvedChatTitle = ResolveChatTitle(conversationId, chatTitle);
                string chatFolder = EnsureChatFolder(
                    ledger, conversationId, resolvedChatTitle, out bool chatFolderChanged);
                if (chatFolderChanged)
                {
                    SaveLedger(ledger);
                }

                string folder = Path.Combine(rootFolder, chatFolder, dayFolder);
                Directory.CreateDirectory(folder);
                return DiskSave.UniquePath(
                    folder, DiskSave.SafeBaseName(title, "抖音", id), ".mp4");
            });
            DownloadJob job = DownloadTracker.Begin(Path.GetFileName(path));
            var progress = new Progress<DownloadTick>(job.Report);

            try
            {
                await HttpRangeStream.DownloadToFileAsync(choice.Url, path, progress, job.Token);
                job.Finish(path);
                await Task.Run(() => MarkSaved(ledger, conversationId, id, title));
                NotifySavedCompleted(conversationId, id);
                App.Log("AUTOSAVE 已存 " + id + " · " + choice.Label + " · " + path);
            }
            catch (Exception ex)
            {
                job.Fail(ex.Message);
                Attempted.TryRemove(SavedKey(conversationId, id), out _);
                App.Log("AUTOSAVE 下载失败 " + id + " · " + ex.Message);
            }
        }
        catch (Exception ex)
        {
            Attempted.TryRemove(SavedKey(conversationId, id), out _);
            App.Log("AUTOSAVE 异常 " + id + " · " + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static string SavedKey(string conversationId, string videoId) =>
        conversationId + "\u001f" + videoId;

    private static void NotifySavedCompleted(string conversationId, string videoId)
    {
        try
        {
            SavedCompleted?.Invoke(conversationId, videoId);
        }
        catch (Exception ex)
        {
            App.Log("AUTOSAVE 通知聊天页失败 · " + ex.GetType().Name);
        }
    }

    private static string ShareAutoSaveTitleOf(
        IEnumerable<ShareAutoSaveChat> chats, string conversationId)
    {
        foreach (ShareAutoSaveChat chat in chats)
        {
            if (string.Equals(chat.Id, conversationId, StringComparison.Ordinal))
            {
                return KnownChatTitle(chat.Title);
            }
        }

        return string.Empty;
    }

    /// <summary>当前会话快照优先；取不到时退回启用开关时记录的名称快照。</summary>
    private static string ResolveChatTitle(string conversationId, string fallbackTitle)
    {
        try
        {
            foreach (ImConversation chat in ImConversationStore.Load())
            {
                if (!string.Equals(chat.Id, conversationId, StringComparison.Ordinal))
                {
                    continue;
                }

                string title = KnownChatTitle(chat.Title);
                if (title.Length > 0)
                {
                    return title;
                }

                title = KnownChatTitle(chat.Nickname);
                if (title.Length > 0)
                {
                    return title;
                }

                break;
            }
        }
        catch (Exception ex)
        {
            App.Log("AUTOSAVE 读取会话名称失败 · " + ex.GetType().Name);
        }

        string fallback = KnownChatTitle(fallbackTitle);
        return fallback.Length > 0 ? fallback : UnknownChatName;
    }

    private static string KnownChatTitle(string? value)
    {
        string title = (value ?? string.Empty).Trim();
        return title.Length > 0 && !string.Equals(title, "抖音用户", StringComparison.Ordinal)
            ? title
            : string.Empty;
    }

    /// <summary>
    /// 已登记的会话沿用原目录，聊天改名不会拆散历史文件；新会话按当前显示名建目录，
    /// 清理后重名时追加会话 ID 的短摘要。
    /// </summary>
    private static string EnsureChatFolder(
        ShareAutoSaveLedger ledger, string conversationId, string title, out bool changed)
    {
        ledger.Chats ??= [];
        changed = false;

        ShareAutoSaveChatFolder? known = null;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ShareAutoSaveChatFolder chat in ledger.Chats)
        {
            if (string.Equals(chat.ConversationId, conversationId, StringComparison.Ordinal))
            {
                known = chat;
                continue;
            }

            if (IsSafeFolderName(chat.FolderName))
            {
                used.Add(chat.FolderName);
            }
        }

        if (known is not null)
        {
            if (IsSafeFolderName(known.FolderName) && !used.Contains(known.FolderName))
            {
                if (!string.Equals(known.Title, title, StringComparison.Ordinal))
                {
                    known.Title = title;
                    changed = true;
                }

                return known.FolderName;
            }
        }

        string desired = SafeFolderName(title);
        string folderName = desired;
        if (used.Contains(folderName))
        {
            string suffix = " - " + ConversationSuffix(conversationId);
            string stem = TruncateFolderName(
                desired, Math.Max(1, MaxChatFolderLength - suffix.Length));
            folderName = stem + suffix;

            for (int i = 2; used.Contains(folderName); i++)
            {
                suffix = " - " + ConversationSuffix(conversationId) + "-" + i;
                stem = TruncateFolderName(
                    desired, Math.Max(1, MaxChatFolderLength - suffix.Length));
                folderName = stem + suffix;
            }
        }

        if (known is null)
        {
            ledger.Chats.Add(new ShareAutoSaveChatFolder
            {
                ConversationId = conversationId,
                Title = title,
                FolderName = folderName,
            });
        }
        else
        {
            known.Title = title;
            known.FolderName = folderName;
        }

        changed = true;
        return folderName;
    }

    private static string SafeFolderName(string? title)
    {
        string normalized = NormalizeFolderTitle(title);
        if (normalized.Length == 0)
        {
            normalized = UnknownChatName;
        }

        string name = TruncateFolderName(normalized, MaxChatFolderLength);
        if (name.Length == 0)
        {
            name = UnknownChatName;
        }

        int dot = name.IndexOf('.');
        string stem = (dot >= 0 ? name[..dot] : name).TrimEnd();
        return ReservedFolderNames.Contains(stem) ? "_" + name : name;
    }

    private static string NormalizeFolderTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(title.Length);
        bool pendingSpace = false;
        foreach (char raw in title.Trim())
        {
            if (char.IsWhiteSpace(raw))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(IsInvalidFolderChar(raw, invalid) ? '_' : raw);
        }

        return builder.ToString().Trim().TrimEnd('.', ' ');
    }

    private static bool IsInvalidFolderChar(char value, char[] invalid) =>
        value < 32
        || value is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*'
        || Array.IndexOf(invalid, value) >= 0;

    private static string TruncateFolderName(string value, int maxLength)
    {
        string trimmed = value.Trim().TrimEnd('.', ' ');
        if (trimmed.Length <= maxLength)
        {
            return trimmed;
        }

        int length = maxLength;
        if (length > 0 && char.IsHighSurrogate(trimmed[length - 1]))
        {
            length--;
        }

        return trimmed[..length].TrimEnd('.', ' ');
    }

    private static bool IsSafeFolderName(string? value) =>
        !string.IsNullOrEmpty(value)
        && value.Length <= MaxChatFolderLength
        && string.Equals(value, SafeFolderName(value), StringComparison.Ordinal);

    private static string ConversationSuffix(string conversationId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(conversationId));
        return Convert.ToHexStringLower(hash)[..8];
    }

    private static string DateFolderOf(long timeMs)
    {
        if (timeMs > 0)
        {
            try
            {
                return DateTimeOffset.FromUnixTimeMilliseconds(timeMs)
                    .ToLocalTime()
                    .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            catch (ArgumentOutOfRangeException)
            {
                // 异常时间戳按本次保存日期归档
            }
        }

        return DateTimeOffset.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private sealed record DownloadQualityOption(string Key, string Label, string Url);

    /// <summary>
    /// 选中档没有就按 QualityFallback 方向挑：Lower 取最低转码档，Higher 取最高；
    /// 原画不在 bit_rate[] 里，只有用户明确选 original 才用它。
    /// </summary>
    private static DownloadQualityOption? Pick(VideoQualitySet qualities, string key, string fallback)
    {
        var tiers = new List<DownloadQualityOption>();
        foreach (VideoQuality tier in qualities.Items)
        {
            if (tier.Url.Length > 0)
            {
                tiers.Add(new DownloadQualityOption(tier.Key, tier.Label, tier.Url));
            }
        }

        if (tiers.Count == 0) return null;

        foreach (DownloadQualityOption tier in tiers)
        {
            if (string.Equals(tier.Key, key, StringComparison.Ordinal)) return tier;
        }

        var transcoded = tiers.Where(static t => t.Key != VideoQuality.OriginalKey).ToList();
        if (transcoded.Count == 0) return tiers[0];

        return string.Equals(fallback, "Higher", StringComparison.Ordinal)
            ? transcoded[0]
            : transcoded[^1];
    }

    /// <summary>自动保存实际落盘目录：自定义目录优先，否则取程序数据目录下的「分享」。</summary>
    public static string ResolveFolder(string? chosen)
    {
        if (!string.IsNullOrWhiteSpace(chosen)) return chosen;

        return Path.Combine(AppDataUsage.Root, "分享");
    }

    private static string VideoIdOf(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return string.Empty;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(content);
            JsonElement root = doc.RootElement;
            string id = FirstString(root, "itemId", "item_id", "aweme_id");
            if (id.Length > 0) return id;

            // 110（分享作品）把作品嵌在 aweme_info 里，id 不在顶层
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("aweme_info", out JsonElement info)
                && info.ValueKind == JsonValueKind.Object
                    ? FirstString(info, "itemId", "item_id", "aweme_id")
                    : string.Empty;
        }
        catch (JsonException) { }
        return string.Empty;
    }

    private static string TitleOf(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return string.Empty;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(content);
            JsonElement root = doc.RootElement;
            string title = FirstString(root, "content_title", "aweme_title", "content_name");
            if (title.Length > 0) return title;

            // 110 的标题在 aweme_info 里，优先 desc，再退 aweme_title（与聊天行解析同一口径）
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("aweme_info", out JsonElement info)
                && info.ValueKind == JsonValueKind.Object
                    ? FirstString(info, "desc", "aweme_title")
                    : string.Empty;
        }
        catch (JsonException) { }
        return string.Empty;
    }

    private static string FirstString(JsonElement root, params string[] names)
    {
        if (root.ValueKind != JsonValueKind.Object) return string.Empty;
        foreach (string name in names)
        {
            if (root.TryGetProperty(name, out JsonElement el)
                && el.ValueKind == JsonValueKind.String)
            {
                string? value = el.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
        }

        return string.Empty;
    }

    // ── 落盘去重账 ──────────────────────────────────────────────────────
    private static ShareAutoSaveLedger? ReadLedger()
    {
        try
        {
            if (!File.Exists(LedgerPath)) return null;
            ShareAutoSaveLedger? ledger = JsonSerializer.Deserialize(File.ReadAllText(LedgerPath),
                ShareAutoSaveJsonContext.Default.ShareAutoSaveLedger);
            if (ledger is not null)
            {
                ledger.Chats ??= [];
                ledger.Items ??= [];
            }

            return ledger;
        }
        catch (Exception ex)
        {
            App.Log("AUTOSAVE 读索引失败 · " + ex.Message);
            return null;
        }
    }

    private static bool LedgerHas(ShareAutoSaveLedger ledger, string conversationId, string id) =>
        ledger.Items.Any(e =>
            string.Equals(e.Id, id, StringComparison.Ordinal)
            && string.Equals(e.ConversationId, conversationId, StringComparison.Ordinal));

    private static ShareAutoSaveLedger LoadLedgerForSave()
    {
        ShareAutoSaveLedger ledger = ReadLedger() ?? new ShareAutoSaveLedger
        {
            Version = CurrentLedgerVersion,
        };
        PublishLedgerEntries(ledger);
        return ledger;
    }

    private static void EnsureSavedIndexLoaded()
    {
        if (Volatile.Read(ref _loaded) != 0)
        {
            return;
        }

        ShareAutoSaveLedger ledger = ReadLedger() ?? new ShareAutoSaveLedger
        {
            Version = CurrentLedgerVersion,
        };
        PublishLedgerEntries(ledger);
    }

    private static void PublishLedgerEntries(ShareAutoSaveLedger ledger)
    {
        if (Volatile.Read(ref _loaded) != 0)
        {
            return;
        }

        lock (LedgerLoadGate)
        {
            if (_loaded != 0)
            {
                return;
            }

            foreach (ShareAutoSaveLedgerEntry entry in ledger.Items)
            {
                if (string.IsNullOrWhiteSpace(entry.Id)
                    || string.IsNullOrWhiteSpace(entry.ConversationId))
                {
                    continue;
                }

                string key = SavedKey(entry.ConversationId, entry.Id);
                Attempted.TryAdd(key, 0);
                Confirmed.TryAdd(key, 0);
            }

            Volatile.Write(ref _loaded, 1);
        }
    }

    private static void MarkSaved(
        ShareAutoSaveLedger file, string conversationId, string id, string title)
    {
        if (!LedgerHas(file, conversationId, id))
        {
            file.Items.Add(new ShareAutoSaveLedgerEntry
            {
                Id = id,
                ConversationId = conversationId,
                Title = title,
                At = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            });
        }

        Confirmed.TryAdd(SavedKey(conversationId, id), 0);
        SaveLedger(file);
    }

    private static void SaveLedger(ShareAutoSaveLedger file)
    {
        string temporaryPath = LedgerPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LedgerPath)!);
            file.Version = CurrentLedgerVersion;
            string json = JsonSerializer.Serialize(file, ShareAutoSaveJsonContext.Default.ShareAutoSaveLedger);
            File.WriteAllText(temporaryPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporaryPath, LedgerPath, overwrite: true);
        }
        catch (Exception ex)
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            App.Log("AUTOSAVE 写索引失败 · " + ex.Message);
        }
    }
}
