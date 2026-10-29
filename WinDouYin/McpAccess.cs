using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinDouYin.Contracts;
using WinDouYin.Controls;
using WinDouYin.Service;

namespace WinDouYin;

/// <summary>
/// 能力勾选页上的一行：一项能力。名称与说明直接取自 <see cref="McpCapabilities.Table"/>——
/// 那是桌面端与 MCP 进程共用的唯一一份文案，不许界面再抄一遍 resw（抄了就会两边说不一样的话）。
/// 刻意不用 record：XamlTypeInfo 生成器会给主构造属性（init 设定器）生成普通赋值，
/// WinUI 档编译时报 CS8852（2026-10-29 实测）；只读属性不生成 setter。
/// </summary>
public sealed partial class McpPermissionOption : ObservableObject
{
    private readonly McpCapabilityInfo _info;

    public McpPermissionOption(McpCapabilityInfo info, bool showHeader)
    {
        _info = info;
        ShowHeader = showHeader;
    }

    /// <summary>落进账本的那枚 id。</summary>
    public string Id => _info.Id;

    public string Title => _info.Title;

    public string Description => _info.Description;

    /// <summary>只有每一段的第一行带小标题（平铺一条列表，不做分组控件）。</summary>
    public bool ShowHeader { get; }

    public Visibility SectionVisibility => ShowHeader ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>段标题。这三枚键在 resw 里必须是裸名：带点的名字在资源表里是"子树 + 子项"，
    /// 代码这条 <c>Strings.Get</c> 按字面查不到（WinUI 档抛 hresult_error，兜底回吐键名上屏）。</summary>
    public string SectionTitle => _info.Section switch
    {
        McpCapabilitySection.PublicContent => Strings.Get("Settings_McpSectionPublic"),
        McpCapabilitySection.AccountData => Strings.Get("Settings_McpSectionAccount"),
        _ => Strings.Get("Settings_McpSectionWrite"),
    };

    [ObservableProperty]
    public partial bool IsChecked { get; set; }
}

/// <summary>
/// 能力清单：勾选页铺这本账，列表那一格与 MCP 的拒绝话术读的是同一批名字。
/// </summary>
public static class McpPermissions
{
    public static int Total => McpCapabilities.All.Count;

    /// <summary>按表里的固定顺序铺一枚可勾选项；段内第一行标记为"带小标题"。</summary>
    public static ObservableCollection<McpPermissionOption> Template(IReadOnlyList<string>? granted = null)
    {
        ObservableCollection<McpPermissionOption> rows = [];
        McpCapabilitySection? previous = null;

        foreach (McpCapabilityInfo info in McpCapabilities.Table)
        {
            bool showHeader = previous != info.Section;
            previous = info.Section;

            rows.Add(new McpPermissionOption(info, showHeader)
            {
                IsChecked = granted?.Contains(info.Id, StringComparer.Ordinal) ?? false,
            });
        }

        return rows;
    }

    public static IReadOnlyList<string> Granted(IEnumerable<McpPermissionOption> rows) =>
        [.. rows.Where(static r => r.IsChecked).Select(static r => r.Id)];
}

/// <summary>
/// 账号菜单里一枚可选项：本机登过的一个号，或最后那枚"跟随当前账号"（<see cref="Uid"/> 为空串）。
/// 每行接入记录各建一份——点菜单项的处理器只拿得到被点的这枚，靠 <see cref="Owner"/> 才知道该往哪条接入记录写。
/// </summary>
public sealed partial class McpAccountOption : ObservableObject
{
    public McpAccountOption(McpAccessRow owner, string uid, string title, string avatarUrl, bool current)
    {
        Owner = owner;
        Uid = uid;
        Title = title;
        AvatarUrl = avatarUrl;
        CurrentMarkVisibility = current ? Visibility.Visible : Visibility.Collapsed;
    }

    internal McpAccessRow Owner { get; }

    /// <summary>落进账本的账号 uid；"跟随当前账号"那枚是空串。</summary>
    public string Uid { get; }

    public string Title { get; }

    public string AvatarUrl { get; }

    /// <summary>这条接入现在走的就是这一枚（菜单右边那枚勾，与标题栏账号菜单同一记号）。</summary>
    public Visibility CurrentMarkVisibility { get; }

    /// <summary>取到的头像；没取到就摆人形字形。</summary>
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
/// 设置页"接入记录"一行。权限与账号写回账本（用户手点才写，装载不写）；
/// 其余字段是 MCP 进程最后一次上报的快照。
/// </summary>
public partial class McpAccessRow : ObservableObject
{
    private string _pinnedUid = string.Empty;
    private string _currentUid = string.Empty;
    private IReadOnlyList<SavedAccountInfo> _saved = [];
    private string _currentAvatarUrl = string.Empty;

    public string Key { get; }

    /// <summary>客户端名 + 版本；没报名字的统一显示"未知客户端"。</summary>
    public string Title { get; }

    public string SeenText { get; }

    public string CallsText { get; }

    /// <summary>账号格上屏的名字：钉了哪个号就报哪个号，没钉就报本机当前号。</summary>
    [ObservableProperty]
    public partial string AccountName { get; set; } = string.Empty;

    /// <summary>账号格按钮上的头像；没有（本机一个号都没登）时由 XAML 摆人形字形。</summary>
    [ObservableProperty]
    public partial ImageSource? AccountAvatar { get; set; }

    [ObservableProperty]
    public partial string AccountTip { get; set; } = string.Empty;

    public bool HasAccountAvatar => AccountAvatar is not null;

    public bool HasAccountGlyph => AccountAvatar is null;

    public ObservableCollection<McpAccountOption> Accounts { get; } = [];

    /// <summary>一个本机号都没有时，菜单里摆一句说明而不是空弹层。</summary>
    public bool HasAccounts => Accounts.Count > 0;

    public bool HasNoAccounts => Accounts.Count == 0;

    /// <summary>能力那一格上的小字（"已开启 12 / 25 项"），真名单在鼠标提示里。</summary>
    [ObservableProperty]
    public partial string CapabilitySummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CapabilityTip { get; set; } = string.Empty;

    internal McpAccessRow(McpAccessEntry entry)
    {
        Key = entry.Key;

        string name = entry.Name.Length == 0 || string.Equals(entry.Name, "unknown", StringComparison.Ordinal)
            ? Strings.Get("Settings_McpUnknownClient")
            : entry.Name;
        Title = entry.Version.Length == 0 ? name : $"{name} {entry.Version}";

        SeenText = FormatSeen(entry.LastSeenUnix);
        CallsText = entry.Calls.ToString();
        _pinnedUid = entry.Account;
        ApplyCapabilities(entry.Capabilities);
    }

    /// <summary>勾完能力回到列表那一页时重算这两串字（写盘由勾选页做，这里只管上屏）。</summary>
    internal void ApplyCapabilities(IReadOnlyList<string> granted)
    {
        IReadOnlyList<string> known = McpCapabilities.Normalize(granted);
        int count = known.Count;
        int total = McpPermissions.Total;

        CapabilitySummary = count switch
        {
            0 => Strings.Get("Settings_McpCapNone"),
            _ when count == total => Strings.Get("Settings_McpCapAll"),
            _ => string.Format(Strings.Get("Settings_McpCapCount"), count, total),
        };

        CapabilityTip = count switch
        {
            0 => Strings.Get("Settings_McpCapNoneTip"),
            _ when count == total => string.Format(Strings.Get("Settings_McpCapAllTip"), total),
            _ => string.Join("、", McpCapabilities.Table
                .Where(row => known.Contains(row.Id))
                .Select(static row => row.Title)),
        };
    }

    /// <summary>
    /// 用本机存档重铺这一行的账号菜单（进页面/点刷新/账号那边有动静都重铺一次）。
    /// 存档由页面从 <see cref="Douyin"/> 门面取，行本身只管显示与写回。
    /// </summary>
    internal void LoadAccounts(IReadOnlyList<SavedAccountInfo> saved, string currentUid)
    {
        _saved = saved;
        _currentUid = currentUid;

        // 钉的那个号可能已在别处被登出、档案里没了：退回"跟随"，别显示一个不存在的名字。
        if (_pinnedUid.Length > 0 && !saved.Any(a => string.Equals(a.Uid, _pinnedUid, StringComparison.Ordinal)))
        {
            _pinnedUid = string.Empty;
        }

        bool follows = _pinnedUid.Length == 0;
        string effective = follows ? currentUid : _pinnedUid;
        _currentAvatarUrl = AvatarOf(effective);

        Accounts.Clear();
        foreach (SavedAccountInfo account in saved)
        {
            // 跟随的时候不给任何一个号打勾：那会儿"用哪个号"是最后那枚"跟随当前账号"在说话。
            Accounts.Add(new McpAccountOption(
                this, account.Uid, DisplayOf(account), account.AvatarUrl,
                !follows && string.Equals(account.Uid, _pinnedUid, StringComparison.Ordinal)));
        }

        if (currentUid.Length > 0 || !follows)
        {
            Accounts.Add(new McpAccountOption(
                this,
                string.Empty,
                currentUid.Length == 0
                    ? Strings.Get("Settings_McpAccountFollow")
                    : $"{Strings.Get("Settings_McpAccountFollow")}（{NameOf(currentUid)}）",
                AvatarOf(currentUid),
                follows));
        }

        AccountName = effective.Length == 0 ? Strings.Get("Settings_McpNotLoggedIn") : NameOf(effective);
        AccountTip = string.Format(
            Strings.Get(follows ? "Settings_McpAccountFollowTip" : "Settings_McpAccountPinnedTip"), AccountName);

        OnPropertyChanged(nameof(HasAccounts));
        OnPropertyChanged(nameof(HasNoAccounts));
        _ = LoadAvatarsAsync();
    }

    partial void OnAccountAvatarChanged(ImageSource? value)
    {
        OnPropertyChanged(nameof(HasAccountAvatar));
        OnPropertyChanged(nameof(HasAccountGlyph));
    }

    /// <summary>菜单点中一枚之后（落盘由调用方做）：把钉的账号换成这一枚，重铺名字、头像与那排勾。</summary>
    internal void SetPinned(string uid)
    {
        _pinnedUid = uid;
        LoadAccounts(_saved, _currentUid);
    }

    /// <summary>按钮与菜单里都摆头像：走封面那套现成的取图+缩解管线，谁先回来谁先上屏。</summary>
    private async Task LoadAvatarsAsync()
    {
        string url = _currentAvatarUrl;
        if (url.Length > 0)
        {
            ImageSource? source = await BlurCover.LoadAvatarAsync(url);
            // 这一发还在飞的时候菜单可能又被重铺过（换号/点刷新）：只有还是同一个头像地址才上屏。
            if (string.Equals(url, _currentAvatarUrl, StringComparison.Ordinal))
            {
                AccountAvatar = source;
            }
        }

        foreach (McpAccountOption option in Accounts.ToArray())
        {
            if (option.Avatar is null && option.AvatarUrl.Length > 0)
            {
                option.Avatar = await BlurCover.LoadAvatarAsync(option.AvatarUrl);
            }
        }
    }

    private string AvatarOf(string uid) => uid.Length == 0
        ? string.Empty
        : _saved.FirstOrDefault(a => string.Equals(a.Uid, uid, StringComparison.Ordinal))?.AvatarUrl ?? string.Empty;

    private string NameOf(string uid) =>
        _saved.FirstOrDefault(a => string.Equals(a.Uid, uid, StringComparison.Ordinal)) is { } account
            ? DisplayOf(account)
            : uid;

    private static string DisplayOf(SavedAccountInfo account) =>
        account.Nickname.Length > 0 ? account.Nickname : account.Uid;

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
