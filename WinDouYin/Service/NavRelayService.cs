using System.Text.Json;

namespace WinDouYin.Service;

using WinDouYin.Views;

/// <summary>
/// 独立聊天窗 → 主窗的跨进程导航信箱。项目不做单实例重定向，两个 exe 进程各跑各的；
/// 聊天里点分享卡/群成员时，独立窗把请求原子落成一个 JSON 文件，主窗用 FileSystemWatcher
/// 收到后回到 UI 线程导航到自己的 ContentFrame（SharedVideoPage / UserProfilePage）。
/// 评论来源上下文（置顶评论 + 上一/下一视频列表）整套跨进程序列化，主窗照常置顶/展开。
/// 落盘位置与 session 等同在 %LOCALAPPDATA%\WinDouYin\，不写正文、不写凭据。
/// 序列化全手工（Utf8JsonWriter/JsonDocument）——本项目 AOT 编译，反射式 JsonSerializer 会报 IL2026/IL3050。
/// </summary>
public static class NavRelayService
{
    private const string FileName = "nav-request.json";
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinDouYin");
    private static string RequestPath => Path.Combine(Folder, FileName);

    /// <summary>评论来源上下文整套跨进程序列化：@我的置顶评论与上一/下一视频列表都在这里。</summary>
    public sealed record Request(
        string Kind, string VideoId, string SecUid, string Nickname, long AtUnixMs,
        SharedReviewArgs? ReviewArgs = null, IReadOnlyList<SharedVideoRef>? Context = null,
        string ConversationId = "");

    /// <summary>独立窗侧：点分享卡 → 请主窗打开视频页，连评论来源与来源会话一起带过去。</summary>
    public static void RequestVideo(
        string videoId, SharedReviewArgs? review, IReadOnlyList<SharedVideoRef>? context,
        string conversationId = "")
    {
        if (videoId.Length == 0) return;
        Write(new Request(
            "video", videoId, "", "", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            review, context, conversationId));
    }

    /// <summary>独立窗侧：点群成员 → 请主窗打开他的主页。</summary>
    public static void RequestUser(string secUid, string nickname)
    {
        if (secUid.Length == 0) return;
        Write(new Request("user", "", secUid, nickname, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    }

    /// <summary>独立窗侧：点「分享自动保存设置」→ 请主窗切到 设置 → 消息 页并定位分享自动保存卡片。</summary>
    public static void RequestSettings() =>
        Write(new Request("settings", "", "", "", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

    private static void Write(Request request)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            string tmp = RequestPath + "." + Environment.ProcessId + ".tmp";
            using (var stream = File.Create(tmp))
            using (var w = new Utf8JsonWriter(stream))
            {
                w.WriteStartObject();
                w.WriteString("kind", request.Kind);
                w.WriteString("videoId", request.VideoId);
                w.WriteString("secUid", request.SecUid);
                w.WriteString("nickname", request.Nickname);
                w.WriteNumber("at", request.AtUnixMs);
                w.WriteString("conversationId", request.ConversationId);
                WriteReview(w, "review", request.ReviewArgs);
                if (request.Context is { Count: > 0 })
                {
                    w.WriteStartArray("context");
                    foreach (SharedVideoRef video in request.Context)
                    {
                        w.WriteStartObject();
                        w.WriteString("videoId", video.VideoId);
                        w.WriteString("title", video.Title);
                        w.WriteString("cover", video.Cover);
                        w.WriteString("author", video.Author);
                        WriteReview(w, "review", video.ReviewArgs);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }
            // 原子落盘：主窗的 watcher 不会读到写了一半的 JSON。
            File.Move(tmp, RequestPath, overwrite: true);
        }
        catch
        {
            // 信箱写失败不影响聊天窗本身
        }
    }

    private static void WriteReview(Utf8JsonWriter w, string name, SharedReviewArgs? review)
    {
        if (review is null)
        {
            w.WriteNull(name);
            return;
        }
        w.WriteStartObject(name);
        w.WriteString("text", review.Text);
        w.WriteString("author", review.Author);
        w.WriteString("commentId", review.CommentId);
        w.WriteString("imageUrl", review.ImageUrl);
        w.WriteString("authorSecUid", review.AuthorSecUid);
        w.WriteEndObject();
    }

    private static SharedReviewArgs? ReadReview(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Object
            ? new SharedReviewArgs(
                GetString(el, "text"), GetString(el, "author"), GetString(el, "commentId"),
                GetString(el, "imageUrl"), GetString(el, "authorSecUid"))
            : null;

    private static string GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? "" : "";

    /// <summary>主窗侧：消费一条请求（读后即删，避免重复导航）。读失败返回 null。</summary>
    public static Request? Consume()
    {
        try
        {
            if (!File.Exists(RequestPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(RequestPath));
            File.Delete(RequestPath);
            JsonElement root = doc.RootElement;
            long at = root.TryGetProperty("at", out JsonElement atEl) ? atEl.GetInt64() : 0;
            // 5 秒以上的陈旧请求丢掉：进程没开时攒下的别在几小时后突然弹出来。
            long age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - at;
            if (age is < 0 or > 5000) return null;

            List<SharedVideoRef>? context = null;
            if (root.TryGetProperty("context", out JsonElement ctxEl) && ctxEl.ValueKind == JsonValueKind.Array)
            {
                context = new List<SharedVideoRef>();
                foreach (JsonElement item in ctxEl.EnumerateArray())
                {
                    context.Add(new SharedVideoRef(
                        GetString(item, "videoId"), ReadReview(item, "review"),
                        GetString(item, "title"), GetString(item, "cover"), GetString(item, "author")));
                }
            }
            return new Request(
                GetString(root, "kind"), GetString(root, "videoId"), GetString(root, "secUid"),
                GetString(root, "nickname"), at, ReadReview(root, "review"), context,
                GetString(root, "conversationId"));
        }
        catch
        {
            return null;
        }
    }

    public static bool IsVideo(Request req) => req.Kind == "video";

    public static bool IsSettings(Request req) => req.Kind == "settings";
}
