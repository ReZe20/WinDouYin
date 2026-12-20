using WinDouYin.Service;

namespace WinDouYin;

/// <summary>
/// 发送键的一档：<c>Enter</c> 直接发、<c>Ctrl+Enter</c> 发（Shift+Enter 两档都是换行）。
/// Tag 落盘，显示名走 resw——与 <see cref="PageCacheSize"/> 同一条口径：
/// AOT 下不做 <c>DisplayMemberPath</c> 反射，下拉直接绑对象、模板绑 <see cref="DisplayName"/>。
/// </summary>
public sealed record MessageSendKeyOption(string Tag, string DisplayKey)
{
    public string DisplayName => Strings.Get(DisplayKey);
}

public static class MessageSendKeys
{
    public const string EnterTag = "Enter";
    public const string CtrlEnterTag = "CtrlEnter";

    // 顺序即下拉顺序；Enter 是默认档（与加这枚设置之前的行为一致）
    public static readonly IReadOnlyList<MessageSendKeyOption> Choices =
    [
        new(EnterTag, "Settings_MessageSendKeyEnter"),
        new(CtrlEnterTag, "Settings_MessageSendKeyCtrlEnter"),
    ];

    /// <summary>盘上的值认不出来（旧档、手改的 json）一律回默认档。</summary>
    public static MessageSendKeyOption Find(string? tag) =>
        Choices.FirstOrDefault(k => string.Equals(k.Tag, tag, StringComparison.Ordinal)) ?? Choices[0];
}

/// <summary>会话内历史搜索一次最多取多少条：条数越多、翻得越全，代价是一次读盘的量与铺格的时间。</summary>
public sealed record MessageHistoryLimitOption(string Tag, string DisplayKey, int Count)
{
    public string DisplayName => Strings.Get(DisplayKey);
}

public static class MessageHistoryLimits
{
    public const string SmallTag = "50";
    public const string NormalTag = "100";
    public const string LargeTag = "200";

    public static readonly IReadOnlyList<MessageHistoryLimitOption> Choices =
    [
        new(SmallTag, "Settings_MessageHistoryLimit50", 50),
        new(NormalTag, "Settings_MessageHistoryLimit100", 100),
        new(LargeTag, "Settings_MessageHistoryLimit200", 200),
    ];

    /// <summary>盘上的值认不出来就回 100（默认档，也是这个设置出现之前写死的那个数）。</summary>
    public static MessageHistoryLimitOption Find(string? tag) =>
        Choices.FirstOrDefault(l => string.Equals(l.Tag, tag, StringComparison.Ordinal)) ?? Choices[1];
}

/// <summary>
/// 分享自动保存画质下拉的一项：Tag 即 <see cref="QualityTiers"/> 的档位键，
/// 显示名与播放设置同一口径（540P … 2160P / 原画）。
/// </summary>
public sealed record ShareAutoSaveQualityOption(string Tag, string DisplayName);

public static class ShareAutoSaveQualities
{
    public static readonly IReadOnlyList<ShareAutoSaveQualityOption> Choices =
        QualityTiers.Keys.Select(static key => new ShareAutoSaveQualityOption(key, QualityTiers.LabelOf(key))).ToArray();

    /// <summary>盘上的值认不出来一律回 540P（默认档，省空间）。</summary>
    public static ShareAutoSaveQualityOption Find(string? tag) =>
        Choices.FirstOrDefault(o => string.Equals(o.Tag, tag, StringComparison.Ordinal)) ?? Choices[0];
}
