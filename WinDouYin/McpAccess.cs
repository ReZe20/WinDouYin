using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinDouYin.Contracts;
using WinDouYin.Controls;
using WinDouYin.Service;

namespace WinDouYin;

/// <summary>
/// 分组卡片里的一项能力：名称与说明直接取自 <see cref="McpCapabilities.Table"/>——
/// 那是桌面端与 MCP 进程共用的唯一一份文案，不许界面再抄一遍 resw（抄了就会两边说不一样的话）。
/// 刻意不用 record：XamlTypeInfo 生成器会给主构造属性（init 设定器）生成普通赋值，
/// WinUI 档编译时报 CS8852（2026-10-29 实测）；只读属性不生成 setter。
/// </summary>
public sealed partial class McpPermissionOption : ObservableObject
{
    private readonly McpCapabilityInfo _info;

    public McpPermissionOption(McpCapabilityInfo info)
    {
        _info = info;
    }

    /// <summary>落进账本的那枚 id。</summary>
    public string Id => _info.Id;

    public string Title => _info.Title;

    public string Description => _info.Description;

    [ObservableProperty]
    public partial bool IsChecked { get; set; }
}

/// <summary>
/// 一组权限 = 一枚数据边界总闸 + 落在这道边界下的那些能力开关。
/// 边界决定"碰不碰这一层数据"，组里的能力决定"这一层里具体允许做哪几件事"，两者都开工具才可用。
/// </summary>
public sealed partial class McpBoundarySection : ObservableObject
{
    private readonly McpBoundaryInfo _info;

    public McpBoundarySection(McpBoundaryInfo info, IEnumerable<McpPermissionOption> options, bool isChecked)
    {
        _info = info;
        Options = [.. options];
        IsChecked = isChecked;
    }

    /// <summary>落进账本的那枚边界 id。</summary>
    public string Id => _info.Id;

    public string Title => _info.Title;

    public string Description => _info.Description;

    /// <summary>这道边界下的能力开关；没有工具落在这一档时是空表。</summary>
    public ObservableCollection<McpPermissionOption> Options { get; }

    /// <summary>空档那一组摆一句说明，不留一片空白（本地写目前还没有工具）。</summary>
    public Visibility EmptyVisibility => Options.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public string EmptyHint => Strings.Get("Settings_McpBoundaryEmpty");

    /// <summary>组头那句"本组共 N 项"；N 为 0 时不摆。</summary>
    public string CountText => Options.Count == 0
        ? string.Empty
        : string.Format(Strings.Get("Settings_McpBoundaryCount"), Options.Count);

    public Visibility CountVisibility => Options.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

    [ObservableProperty]
    public partial bool IsChecked { get; set; }
}

/// <summary>
/// 权限清单：按四枚数据边界分组铺这本账，MCP 那份拒绝话术读的是同一批名字。
/// </summary>
public static class McpPermissions
{
    public static int Total => McpCapabilities.All.Count;

    /// <summary>四组照 <see cref="McpBoundaries.Table"/> 的顺序摆，组内照 <see cref="McpCapabilities.Table"/> 的顺序摆。</summary>
    public static ObservableCollection<McpBoundarySection> Template(
        IReadOnlyList<string>? capabilities,
        IReadOnlyList<string>? scopes)
    {
        HashSet<string> grantedCaps = new(StringComparer.Ordinal);
        if (capabilities is not null)
        {
            foreach (string id in capabilities.Where(McpCapabilities.IsValid))
            {
                grantedCaps.Add(id);
            }
        }

        HashSet<string> grantedScopes = new(StringComparer.Ordinal);
        if (scopes is not null)
        {
            foreach (string id in scopes.Where(McpBoundaries.IsValid))
            {
                grantedScopes.Add(id);
            }
        }

        ObservableCollection<McpBoundarySection> sections = [];
        foreach (McpBoundaryInfo boundary in McpBoundaries.Table)
        {
            sections.Add(new McpBoundarySection(
                boundary,
                McpCapabilities.In(boundary.Boundary).Select(info => new McpPermissionOption(info)
                {
                    IsChecked = grantedCaps.Contains(info.Id),
                }),
                grantedScopes.Contains(boundary.Id)));
        }

        return sections;
    }

    public static IReadOnlyList<string> Granted(IEnumerable<McpPermissionOption> rows) =>
        [.. rows.Where(static r => r.IsChecked).Select(static r => r.Id)];

    public static IReadOnlyList<string> GrantedScopes(IEnumerable<McpBoundarySection> sections)
    {
        HashSet<string> on = new(StringComparer.Ordinal);
        foreach (McpBoundarySection section in sections)
        {
            if (section.IsChecked)
            {
                on.Add(section.Id);
            }
        }

        return [.. McpBoundaries.Table.Where(row => on.Contains(row.Id)).Select(static row => row.Id)];
    }
}

/// <summary>
/// 一枚账号头像（列表那一行的账号格、分组里的账号行共用）。
/// 取到的头像回来后填 <see cref="Avatar"/>；没取到就摆人形字形。
/// </summary>
public sealed partial class McpAccountAvatar : ObservableObject
{
    public McpAccountAvatar(string uid, string name, string avatarUrl)
    {
        Uid = uid;
        Name = name;
        AvatarUrl = avatarUrl;
    }

    public string Uid { get; }

    /// <summary>昵称；档案里已经没这一号时就是 uid 本身。</summary>
    public string Name { get; }

    public string AvatarUrl { get; }

    [ObservableProperty]
    public partial ImageSource? Avatar { get; set; }

    public bool HasAvatar => Avatar is not null;

    public bool HasGlyph => Avatar is null;

    partial void OnAvatarChanged(ImageSource? value)
    {
        OnPropertyChanged(nameof(HasAvatar));
        OnPropertyChanged(nameof(HasGlyph));
    }
}

/// <summary>
/// 分组卡片：一个 SettingsExpander＝一个分组（组名 + 该组账号 + 四组权限）。
/// 权限那一段按四枚数据边界分组，每组头一枚总闸、组内是落在这道边界下的能力开关。
/// 账号与分组是一对一——同一个号只能待在一个组里，界面上已被别组占住的号不再可勾。
/// </summary>
public sealed partial class McpGroupCard : ObservableObject
{
    public McpGroupCard(
        string name,
        IReadOnlyList<string> accounts,
        IReadOnlyList<string> capabilities,
        IReadOnlyList<string> scopes)
    {
        Name = name;
        Accounts = [];
        foreach (string uid in accounts)
        {
            Accounts.Add(new McpAccountAvatar(uid, uid, string.Empty));
        }

        Sections = McpPermissions.Template(capabilities, scopes);
    }

    [ObservableProperty]
    public partial string Name { get; set; }

    /// <summary>该组的账号（按勾选顺序）；头像与昵称由页面按本机档案补齐。</summary>
    public ObservableCollection<McpAccountAvatar> Accounts { get; }

    /// <summary>该组的四组权限：一枚数据边界总闸 + 组内那些能力开关。</summary>
    public ObservableCollection<McpBoundarySection> Sections { get; }

    /// <summary>摊平的全部能力开关（全选、全不选与统计看它）。</summary>
    public IEnumerable<McpPermissionOption> Options => Sections.SelectMany(static s => s.Options);

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    public bool HasAccounts => Accounts.Count > 0;

    public bool HasNoAccounts => Accounts.Count == 0;

    /// <summary>展开头下面那句：几个账号、开了几项能力。</summary>
    public string Summary
    {
        get
        {
            int total = McpPermissions.Total;
            int count = Options.Count(static o => o.IsChecked);
            return string.Format(Strings.Get("Settings_McpGroupSummary"), Accounts.Count, count, total);
        }
    }

    /// <summary>账号行要是空的，摆一句说明而不是一片空白。</summary>
    public Visibility EmptyAccountsVisibility => HasNoAccounts ? Visibility.Visible : Visibility.Collapsed;

    internal IReadOnlyList<string> AccountUids => [.. Accounts.Select(static a => a.Uid)];

    internal IReadOnlyList<string> Granted => McpPermissions.Granted(Options);

    internal IReadOnlyList<string> GrantedScopes => McpPermissions.GrantedScopes(Sections);

    /// <summary>用本机档案把这一组账号的昵称与头像补齐（档案里没这一号就按 uid 显示、摆人形字形）。</summary>
    internal void FillAccounts(IReadOnlyList<SavedAccountInfo> saved)
    {
        string[] uids = [.. Accounts.Select(static a => a.Uid)];
        Accounts.Clear();
        foreach (string uid in uids)
        {
            SavedAccountInfo? account = McpAccounts.Find(saved, uid);
            Accounts.Add(new McpAccountAvatar(
                uid,
                account is null ? uid : McpAccounts.DisplayOf(account),
                account?.AvatarUrl ?? string.Empty));
        }

        RefreshSummary();
        _ = McpAccounts.LoadAvatarsAsync(Accounts);
    }

    internal void RefreshSummary()
    {
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasAccounts));
        OnPropertyChanged(nameof(HasNoAccounts));
        OnPropertyChanged(nameof(EmptyAccountsVisibility));
    }
}

/// <summary>本机账号档案与头像的共用小事：三处地方都要"昵称优先、没昵称用 uid"，以及把头像取回来。</summary>
internal static class McpAccounts
{
    public static string DisplayOf(SavedAccountInfo account) =>
        account.Nickname.Length > 0 ? account.Nickname : account.Uid;

    public static SavedAccountInfo? Find(IReadOnlyList<SavedAccountInfo> saved, string uid) =>
        saved.FirstOrDefault(a => string.Equals(a.Uid, uid, StringComparison.OrdinalIgnoreCase));

    /// <summary>按头像地址逐个取图（谁先回来谁先上屏）；档案里没这一号或没地址的直接跳过。</summary>
    public static async Task LoadAvatarsAsync(IEnumerable<McpAccountAvatar> avatars)
    {
        foreach (McpAccountAvatar avatar in avatars.ToArray())
        {
            if (avatar.Avatar is null && avatar.AvatarUrl.Length > 0)
            {
                avatar.Avatar = await BlurCover.LoadAvatarAsync(avatar.AvatarUrl);
            }
        }
    }

    /// <summary>新建分组弹窗的候选行也带头像，取图口径与分组卡里的账号行一致。</summary>
    public static async Task LoadAvatarsAsync(IEnumerable<McpAccountChoice> choices)
    {
        foreach (McpAccountChoice choice in choices.ToArray())
        {
            if (choice.Avatar is null && choice.AvatarUrl.Length > 0)
            {
                choice.Avatar = await BlurCover.LoadAvatarAsync(choice.AvatarUrl);
            }
        }
    }
}

/// <summary>
/// 新建分组时勾账号用的一枚候选：已在别的组里的号不可勾，提示里说明被哪个组占着。
/// </summary>
public sealed partial class McpAccountChoice : ObservableObject
{
    public McpAccountChoice(string uid, string title, string avatarUrl, string takenBy)
    {
        Uid = uid;
        Title = title;
        AvatarUrl = avatarUrl;
        TakenBy = takenBy;
    }

    public string Uid { get; }

    public string Title { get; }

    public string AvatarUrl { get; }

    private string TakenBy { get; }

    [ObservableProperty]
    public partial ImageSource? Avatar { get; set; }

    public bool HasAvatar => Avatar is not null;

    public bool HasGlyph => Avatar is null;

    public bool IsPickable => TakenBy.Length == 0;

    /// <summary>已被别的组占住时，昵称后面跟一句"（已在「组名」分组）"。</summary>
    public string GroupSuffix => TakenBy.Length == 0
        ? string.Empty
        : $"（{string.Format(Strings.Get("Settings_McpGroupTakenSuffix"), TakenBy)}）";

    public Visibility GroupSuffixVisibility =>
        TakenBy.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

    public string TakenNote => TakenBy.Length == 0
        ? string.Empty
        : string.Format(Strings.Get("Settings_McpGroupTakenNote"), TakenBy);

    partial void OnAvatarChanged(ImageSource? value)
    {
        OnPropertyChanged(nameof(HasAvatar));
        OnPropertyChanged(nameof(HasGlyph));
    }

    [ObservableProperty]
    public partial bool IsChecked { get; set; }
}

/// <summary>
/// 设置页"接入记录"一行：显示这一行的状态、分组概况与账号头像；令牌与分组在三级页里处理。
/// 策略决定这一行存不存在、有没有令牌；用量补最后活跃、调用数与来源。
/// </summary>
public partial class McpAccessRow : ObservableObject
{
    private IReadOnlyList<SavedAccountInfo> _saved = [];

    public McpAccessRow(McpAccessEntry entry)
    {
        Apply(entry);
        ApplyGroups(entry.Groups);
    }

    public string Key { get; private set; } = string.Empty;

    /// <summary>客户端名 + 版本；没报名字的统一显示"未知客户端"。</summary>
    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SeenText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CallsText { get; set; } = string.Empty;

    /// <summary>已接入 / 待批准 / 未授权（令牌已撤销）。</summary>
    [ObservableProperty]
    public partial string StateText { get; set; } = string.Empty;

    /// <summary>这一行是否已经在策略里（false＝只在用量里出现，等批准）。</summary>
    [ObservableProperty]
    public partial bool InPolicy { get; set; }

    /// <summary>策略里有没有令牌哈希（false＝没生成过或已撤销）。</summary>
    [ObservableProperty]
    public partial bool HasToken { get; set; }

    /// <summary>只在用量里出现＝待批准。</summary>
    [ObservableProperty]
    public partial bool Pending { get; set; }

    public string TokenFingerprint { get; private set; } = string.Empty;

    /// <summary>状态细节：已接入给"令牌指纹 + 授权时间"；待批准给一句解释。</summary>
    public string StateDetail { get; private set; } = string.Empty;

    /// <summary>客户端程序路径（只在待批准行里有用）；空串表示用量里没记到。</summary>
    public string SourceText { get; private set; } = string.Empty;

    /// <summary>这一行当前的分组（保存时整份替换）。</summary>
    public IReadOnlyList<McpAccessGroup> Groups { get; private set; } = [];

    /// <summary>该接入所有分组里出现的账号，按分组顺序排、同一个号只出现一次。</summary>
    public ObservableCollection<McpAccountAvatar> Accounts { get; } = [];

    public bool HasAccounts => Accounts.Count > 0;

    public bool HasNoAccounts => Accounts.Count == 0;

    /// <summary>能力那一格上的小字（"2 个分组" / "未建立分组" / "待批准"），组名与账号数在鼠标提示里。</summary>
    [ObservableProperty]
    public partial string CapabilitySummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CapabilityTip { get; set; } = string.Empty;

    /// <summary>策略或用量变了：刷新状态、标题与统计，分组另外重铺。</summary>
    internal void Refresh(McpAccessEntry entry)
    {
        Apply(entry);
        ApplyGroups(entry.Groups);
        OnPropertyChanged(nameof(StateDetail));
        OnPropertyChanged(nameof(SourceText));
    }

    private void Apply(McpAccessEntry entry)
    {
        Key = entry.Key;

        string name = entry.Name.Length == 0 || string.Equals(entry.Name, "unknown", StringComparison.Ordinal)
            ? Strings.Get("Settings_McpUnknownClient")
            : entry.Name;
        Title = entry.Version.Length == 0 ? name : $"{name} {entry.Version}";

        SeenText = FormatSeen(entry.LastSeenUnix);
        CallsText = entry.Calls.ToString();
        InPolicy = entry.InPolicy;
        Pending = entry.Pending;
        HasToken = entry.TokenHash.Length > 0;
        TokenFingerprint = entry.TokenHash.Length >= 8 ? entry.TokenHash[..8] : string.Empty;
        SourceText = entry.Path;

        StateText = entry.Pending
            ? Strings.Get("Settings_McpStatePending")
            : HasToken
                ? Strings.Get("Settings_McpStateApproved")
                : Strings.Get("Settings_McpStateRevoked");

        StateDetail = entry.Pending
            ? Strings.Get("Settings_McpStatePendingDetail")
            : HasToken
                ? string.Format(
                    Strings.Get("Settings_McpStateApprovedDetail"),
                    TokenFingerprint,
                    FormatDate(entry.ApprovedUnix))
                : Strings.Get("Settings_McpStateNoTokenDetail");
    }

    /// <summary>行上的分组概况与账号头像：进页面/点刷新/从三级页返回时都重铺一次。</summary>
    internal void ApplyGroups(IReadOnlyList<McpAccessGroup> groups)
    {
        Groups = groups;

        if (Pending)
        {
            CapabilitySummary = Strings.Get("Settings_McpStatePending");
            CapabilityTip = Strings.Get("Settings_McpStatePendingDetail");
        }
        else
        {
            CapabilitySummary = groups.Count == 0
                ? Strings.Get("Settings_McpRowNoGroup")
                : string.Format(Strings.Get("Settings_McpRowGroups"), groups.Count);
            CapabilityTip = groups.Count == 0
                ? Strings.Get("Settings_McpGroupsEmptyTip")
                : string.Join("\n", groups.Select(static g =>
                    $"{g.Name}：{string.Format(Strings.Get("Settings_McpGroupAccountsCount"), g.Accounts.Count)}，"
                    + string.Format(Strings.Get("Settings_McpGroupCapsCount"), g.Capabilities.Count)));
        }

        RebuildAccounts(_saved);
    }

    /// <summary>用本机档案把头像与昵称补齐（档案里没这一号就按 uid 显示、摆人形字形）。</summary>
    internal void RebuildAccounts(IReadOnlyList<SavedAccountInfo> saved)
    {
        _saved = saved;
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        Accounts.Clear();
        foreach (McpAccessGroup group in Groups)
        {
            foreach (string uid in group.Accounts)
            {
                if (!seen.Add(uid))
                {
                    continue;
                }

                SavedAccountInfo? account = McpAccounts.Find(saved, uid);
                Accounts.Add(new McpAccountAvatar(
                    uid,
                    account is null ? uid : McpAccounts.DisplayOf(account),
                    account?.AvatarUrl ?? string.Empty));
            }
        }

        OnPropertyChanged(nameof(HasAccounts));
        OnPropertyChanged(nameof(HasNoAccounts));
        _ = McpAccounts.LoadAvatarsAsync(Accounts);
    }

    private static string FormatDate(long unix)
    {
        if (unix <= 0)
        {
            return Strings.Get("Settings_McpSeenNever");
        }

        return DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    }

    /// <summary>最后活跃：刚刚 / N 分钟前 / N 小时前 / N 天前，超过一个月直接给日期。</summary>
    private static string FormatSeen(long unix)
    {
        if (unix <= 0)
        {
            return Strings.Get("Settings_McpSeenNever");
        }

        long seconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - unix;
        if (seconds < 60)
        {
            return Strings.Get("Settings_McpSeenJustNow");
        }

        if (seconds < 3600)
        {
            return string.Format(Strings.Get("Settings_McpSeenMinutes"), seconds / 60);
        }

        if (seconds < 86400)
        {
            return string.Format(Strings.Get("Settings_McpSeenHours"), seconds / 3600);
        }

        if (seconds < 86400 * 30)
        {
            return string.Format(Strings.Get("Settings_McpSeenDays"), seconds / 86400);
        }

        return DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("yyyy-MM-dd");
    }
}
