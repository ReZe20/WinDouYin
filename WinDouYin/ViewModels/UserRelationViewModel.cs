using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using WinDouYin.Contracts;

namespace WinDouYin.ViewModels;

/// <summary>
/// 关注/粉丝列表里的一行。数据来自既有的 <c>relation/list</c> 读链（<see cref="UserInfo"/>），
/// 头像按 2 倍封顶解码；点卡片的命中区进对方主页。
///
/// 行自带关注状态（<see cref="FollowStatus"/>）与忙碌位：等宽卡片里直接摆「关注 / 回关 / 已关注」，
/// 点完以**重取回来的 follow_status** 为准（commit 族滞后一拍，与主页同一口径，见
/// <see cref="UserRelationViewModel.ToggleFollowAsync"/>）。
/// </summary>
public sealed partial class UserRelationRow : INotifyPropertyChanged
{
    private const int AvatarDecodeWidth = 96;

    /// <summary>服务端 <c>follow_status</c>：0 未关注 / 1 已关注 / 2 对方关注我（可回关）/ 3 互关。</summary>
    private int _followStatus;

    private bool _busy;

    /// <summary>这一行来自「粉丝」档：未关注时要显示「回关」而不是「关注」。</summary>
    private readonly bool _followers;

    public UserRelationRow(UserInfo user, bool followers)
    {
        User = user;
        SecUid = user.SecUid;
        Uid = user.Uid;
        _followers = followers;
        Name = user.Nickname.Length > 0 ? user.Nickname : "抖音用户";
        // 卡面那一行：三项统一「文字左、数字右」，与展开卡的「作品 1 / 抖音号：xxx」同一读法。
        // 关注数排最前；原先粉丝、获赞是「104粉丝 / 45获赞」，和「关注 1453」方向相反，一行里来回切看着乱。
        StatsText = string.Join(" · ", new[]
        {
            user.FollowingCount > 0 ? "关注 " + CountText.FormatCn(user.FollowingCount) : string.Empty,
            user.FollowerCount > 0 ? "粉丝 " + CountText.FormatCn(user.FollowerCount) : string.Empty,
            user.TotalFavorited > 0 ? "获赞 " + CountText.FormatCn(user.TotalFavorited) : string.Empty,
        }.Where(static s => s.Length > 0));
        StatsVisibility = StatsText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SignatureVisibility = user.Signature.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        // 展开卡只补卡面没有的作品数：关注数已经上卡面，再列一遍就是同一张卡里重复计数
        DetailStatsText = user.AwemeCount > 0
            ? "作品 " + CountText.FormatCn(user.AwemeCount)
            : string.Empty;
        DetailStatsVisibility = DetailStatsText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Initials = Name[..1];
        Avatar = user.Avatar.Length > 0
            ? new BitmapImage(new Uri(user.Avatar)) { DecodePixelWidth = AvatarDecodeWidth }
            : null;
        _followStatus = user.FollowStatus;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public UserInfo User { get; }

    public string SecUid { get; }

    /// <summary>抖音号（服务端 <c>unique_id</c>，没有就退 <c>short_id</c>）：搜索框那句「或抖音号」靠它兑现。</summary>
    public string Handle => User.Handle;

    /// <summary>关注写链要的数字 uid（<c>commit/follow/user</c> 的 <c>user_id</c>）。</summary>
    public string Uid { get; }

    public string Name { get; }

    public string StatsText { get; }

    /// <summary>悬停浮卡上补的那一数（作品）；关注 / 粉丝 / 获赞都在卡面那一行了。</summary>
    public string DetailStatsText { get; }

    /// <summary>没作品数时把右列那枚 TextBlock 收掉，Grid 的 Auto 列跟着收成 0 宽。</summary>
    public Visibility DetailStatsVisibility { get; }

    /// <summary>浮卡里那行「抖音号：xxx」。卡面为了留白没放它，展开时补上。</summary>
    public string HandleText => Handle.Length > 0
        ? string.Format(Strings.Get("Relation_Handle"), Handle)
        : string.Empty;

    public Visibility HandleVisibility => Handle.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string Initials { get; }

    public ImageSource? Avatar { get; }

    public Visibility StatsVisibility { get; }

    public Visibility SignatureVisibility { get; }

    /// <summary>签名原文直接绑，不另存。</summary>
    public string Signature => User.Signature;

    public int FollowStatus => _followStatus;

    /// <summary>
    /// 我关注 TA 了没有。判据是 <c>&gt; 0</c>，与主页 <c>IsFollowing</c> 同一口径。
    ///
    /// 2026-11-10 探针（NativeCheck --relations-check）实测两份列表的分布：关注档 <c>1×18 / 2×2</c>、
    /// 粉丝档 <c>0×5 / 2×6</c>——**2 在关注档也出现**，而关注档里的人本来就都是"我关注了"的，
    /// 所以 2 不能读成「待回关」，它是"双方都关注"（互关）。按值绝对判断会把关注档里那两条
    /// 错画成「回关」（点下去是重复关注），所以「关注/回关」只跟 <c>_followers</c> 档位走。
    /// </summary>
    public bool IsFollowed => _followStatus > 0;

    /// <summary>正在发写链：两个按钮一起禁掉，避免连点打穿。</summary>
    public bool Busy => _busy;

    public bool FollowEnabled => !_busy;

    /// <summary>没关注的人（<c>follow_status=0</c>）走这枚强调色按钮：关注档写「关注」，粉丝档写「回关」。</summary>
    public Visibility FollowVisibility => _followStatus == 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>已关注的人（<c>follow_status&gt;0</c>）走次要按钮，再点就是取关。</summary>
    public Visibility FollowingVisibility => _followStatus > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string FollowText => _followers
        ? Strings.Get("Relation_FollowBack")
        : Strings.Get("Relation_Follow");

    public string FollowingText => Strings.Get("Relation_Following");

    /// <summary>互关徽章：2 或 3 都是"双方都关注"（探针里两份列表都只在这些值上出现）。</summary>
    public Visibility MutualVisibility => _followStatus is 2 or 3 ? Visibility.Visible : Visibility.Collapsed;

    public void SetFollowStatus(int status)
    {
        if (_followStatus == status)
        {
            return;
        }

        _followStatus = status;
        Notify(nameof(FollowStatus));
        Notify(nameof(IsFollowed));
        Notify(nameof(FollowVisibility));
        Notify(nameof(FollowingVisibility));
        Notify(nameof(FollowText));
        Notify(nameof(MutualVisibility));
    }

    public void SetBusy(bool busy)
    {
        if (_busy == busy)
        {
            return;
        }

        _busy = busy;
        Notify(nameof(Busy));
        Notify(nameof(FollowEnabled));
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// 他人主页进来那一刻的预取：关注、粉丝两张列表的第一页一起问服务端。
/// <para>
/// 目的有两个：① 点击入口之前就知道这份名单能不能看（<c>status_code=2096 由于该用户隐私设置，
/// 列表不可见</c>），不能看就在主页当场提示，不用先跳进二级页面再吃一行空态；
/// ② 第一页的数据顺手带给 <see cref="UserRelationViewModel"/>，进列表页/切档都不用再发一遍。
/// </para>
/// <para>
/// 两枚 Task 在构造时就起跑（不等用户点）；同一枚 Task 既给主页判权限、也给列表页当种子，
/// 所以"预取还没回来就点了"也不会发第二发——列表页跟着这一枚等完即可。
/// 生命周期跟着主页那次导航：换人作废、重新进来重取，不设全局缓存，免得隐私设置改了还拿旧结论。
/// </para>
/// </summary>
public sealed class RelationListProbe
{
    /// <summary>一发的结果：拿到第一页 / 服务端回绝（隐私可见与否分开记）/ 其它错。</summary>
    public sealed record Outcome(UserInfoPage? Page, string Error, bool Hidden);

    private readonly Task<Outcome> _following;
    private readonly Task<Outcome> _followers;

    public RelationListProbe(string secUid)
    {
        _following = FetchAsync(secUid, followers: false);
        _followers = FetchAsync(secUid, followers: true);
    }

    private static async Task<Outcome> FetchAsync(string secUid, bool followers)
    {
        try
        {
            UserInfoPage page = await Task.Run(() => followers
                ? Douyin.Feed.FollowersAsync(0, UserRelationViewModel.PageSize, CancellationToken.None, 0, secUid)
                : Douyin.Feed.FollowingAsync(0, UserRelationViewModel.PageSize, CancellationToken.None, 0, secUid));
            return new Outcome(page, string.Empty, false);
        }
        catch (Exception ex)
        {
            // 2096 的原文是「关注列表 status_code=2096 由于该用户隐私设置，列表不可见」；
            // 别的错（HTTP、风控、没登录）不当隐私拦，点击照常进二级页面，由那边显示取数失败。
            string error = ex.Message;
            bool hidden = error.Contains("隐私", StringComparison.Ordinal)
                || error.Contains("不可见", StringComparison.Ordinal)
                || error.Contains("2096", StringComparison.Ordinal);
            return new Outcome(null, error, hidden);
        }
    }

    public Task<Outcome> GetAsync(bool followers) => followers ? _followers : _following;
}

/// <summary>
/// 「关注 / 粉丝」列表的数据面。读链就是工程里既有的 <see cref="NativeFeed.FollowingAsync"/> /
/// <see cref="NativeFeed.FollowersAsync"/>（<c>max_time</c> 翻页，offset 服务端忽略）。
/// 2026-11-10 起也认他人的 sec_uid（主页回包里那一枚）：接口本身按人认，对方开了隐私会回
/// <c>status_code=2096 由于该用户隐私设置，列表不可见</c>，那一档在界面上接成一句人话。
/// </summary>
public sealed partial class UserRelationViewModel : INotifyPropertyChanged
{
    internal const int PageSize = 20;

    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);

    /// <summary>已加载的全部行（服务端顺序）；<see cref="Rows"/> 是它按搜索词过滤后的那一份。</summary>
    private readonly List<UserRelationRow> _all = [];

    /// <summary>
    /// 看的是谁的名单：空＝自己的；非空＝他人主页传来的那个 sec_uid。
    /// 服务端按它认人（2026-11-10 实测：接口认他人的 sec_uid；对方开了隐私会回
    /// <c>status_code=2096 由于该用户隐私设置，列表不可见</c>，所以这一档的错误文案要单独给）。
    /// </summary>
    private string _secUserId = string.Empty;

    /// <summary>他人主页进来时那位的昵称（页头那行归属说明用；自己的名单为空）。</summary>
    private string _ownerNickname = string.Empty;

    /// <summary>从他人主页带过来的预取（第一页 + 能不能看）；自己的名单为 null。</summary>
    private RelationListProbe? _probe;
    private string _query = string.Empty;
    private bool _followers;
    private long _nextMaxTime;
    private bool _hasMore = true;
    private bool _loading;
    /// <summary>
    /// 列表为空时那块居中提示（图标 + 标题 + 说明）。三件分开存而不是拼一个字符串：
    /// 界面上是 WinUI 那套空白态的写法（系统图标 + type ramp + 语义画刷），
    /// 隐私不可见、真空、搜索无结果、取数失败各自一套话，不能都塞进一行灰字里。
    /// </summary>
    private string _statusTitle = string.Empty;
    private string _statusDetail = string.Empty;
    private string _statusGlyph = GlyphPeople;

    /// <summary>服务端说这份名单隐私不可见（2096）：后面的空态都得让位给这一句。</summary>
    private bool _listHidden;

    private int _total;
    private int _gen;

    /// <summary>视图：true＝等宽卡片墙（默认），false＝整宽单列行。页头右上角那枚下拉切它。</summary>
    private bool _grid = true;

    /// <summary>排序：false＝综合（关注档发 1、粉丝档发 4）、true＝最早关注（两档都发 3）。
    /// 切档不重置——官方弹层的排序是跨档保持的。</summary>
    private bool _earliest;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>写链失败的落地提示（页面接成页头下方那行字幕，3 秒自收）。</summary>
    public event Action<string>? Tip;

    public ObservableCollection<UserRelationRow> Rows { get; } = [];

    public bool IsFollowers => _followers;

    /// <summary>看的是自己的名单（空 sec_uid，或主页传回来的那一枚恰好就是自己）。</summary>
    private bool ViewingSelf => _secUserId.Length == 0
        || string.Equals(_secUserId, Douyin.Feed.MySecUid, StringComparison.Ordinal);

    /// <summary>
    /// 页头的归属说明：「XXX 的粉丝」。自己的名单不出这一行——页签已经说清楚，再写一遍是废话。
    /// </summary>
    public string OwnerLabel => !ViewingSelf && _ownerNickname.Length > 0
        ? _ownerNickname + (_followers ? "的粉丝" : "的关注")
        : string.Empty;

    public Visibility OwnerVisibility => OwnerLabel.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 这份名单的规模（「共 37 人」）。它是数据摘要、不是视图切换的选项，所以不挂在 SelectorBar 旁边
    /// ——那个控件只接受 Text / Icon，数字贴上去会被读成第三个页签；这里跟着列表走。
    /// </summary>
    public string CountLabel => _total > 0
        ? string.Format(Strings.Get("Relation_Count"), CountText.FormatCn(_total))
        : string.Empty;

    public Visibility CountVisibility => _total > 0 ? Visibility.Visible : Visibility.Collapsed;

    public bool HasMore => _hasMore;

    public bool IsLoading => _loading;

    public Visibility LoadingVisibility => _loading ? Visibility.Visible : Visibility.Collapsed;

    public bool IsGrid => _grid;

    /// <summary>两台列表（卡片墙 / 单列行）挂同一本账，只按这两个可见性互斥显示。</summary>
    public Visibility GridVisibility => _grid ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ListVisibility => _grid ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>页头那枚菜单按钮的图标跟着当前排列方式走：E8A9=ViewAll（多列）、E8FD=List（单列）。</summary>
    public string ViewGlyph => _grid ? "\uE8A9" : "\uE8FD";

    /// <summary>空白态那枚图标（Segoe Fluent Icons）：人／锁／放大镜／感叹号。</summary>
    private const string GlyphPeople = "\uE716";
    private const string GlyphLock = "\uE72E";
    private const string GlyphSearch = "\uE721";
    private const string GlyphError = "\uE783";

    public string StatusTitle => _statusTitle;

    public string StatusDetail => _statusDetail;

    public string StatusGlyph => _statusGlyph;

    /// <summary>说明那行只在有字时出现——隐私那一档就是一句话，底下不该再空出一行。</summary>
    public Visibility StatusDetailVisibility =>
        _statusDetail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>有标题才显示那一块；列表有内容时整块收起（不占位、不挡滚动）。</summary>
    public Visibility StatusVisibility => _statusTitle.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>排序按钮上的字：综合排序 / 最早关注（文案在 resw，View 里那枚 DropDownButton 直接绑）。</summary>
    public string SortLabel => _earliest
        ? Strings.Get("Relation_SortEarliest/Text")
        : Strings.Get("Relation_SortComposite/Text");

    /// <summary>
    /// 排序按钮只给粉丝档。2026-11-10 探针三次复现：关注档 <c>source_type=3</c>（最早关注）
    /// 第二页只回 1 条、且与第一页重复——游标给了但翻不动；粉丝档 3 正常（20 + 17 = 37 全量）。
    /// 关注档只有综合（1）能续页，摆一个只有一项的菜单没意义，干脆不显示。
    /// </summary>
    /// <summary>
    /// 排序只给自己的粉丝档：别人的名单没验过 <c>source_type</c> 认不认（自己那两档的实测见上），
    /// 摆一个可能不生效的菜单比不摆更糟。
    /// </summary>
    public Visibility SortVisibility => _followers && ViewingSelf ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 切排序：两档都重拉第一页（<see cref="LoadAsync"/> 会清账、清游标、作废旧请求）；
    /// 「最早关注」两档都发 <c>source_type=3</c>，综合则交给取数层按档取默认。
    /// </summary>
    public Task SetSortAsync(bool earliest)
    {
        if (_earliest == earliest)
        {
            return Task.CompletedTask;
        }

        _earliest = earliest;
        Notify(nameof(SortLabel));
        return LoadAsync(_followers, _secUserId, _ownerNickname, _probe);
    }

    /// <summary>切换单列 / 多列（只换显示形态，账本、翻页游标、行对象都不动）。</summary>
    public void SetGrid(bool grid)
    {
        if (_grid == grid)
        {
            return;
        }

        _grid = grid;
        Notify(nameof(IsGrid));
        Notify(nameof(GridVisibility));
        Notify(nameof(ListVisibility));
        Notify(nameof(ViewGlyph));
    }

    /// <summary>
    /// 搜索框（官方弹层里那句「搜索用户名字或抖音号」）：**本地过滤已加载的行**，昵称或抖音号任一命中即可。
    /// 不发新请求——<c>relation/list</c> 没有关键词参数，官方网页版也只在已加载名单里筛。
    /// 局限：只覆盖已经翻到的那部分，没翻到的行不在候选里。
    /// </summary>
    public void SetSearch(string query)
    {
        string q = (query ?? string.Empty).Trim();
        if (string.Equals(q, _query, StringComparison.Ordinal))
        {
            return;
        }

        _query = q;
        RebuildRows();
    }

    private void RebuildRows()
    {
        Rows.Clear();
        foreach (UserRelationRow row in _all)
        {
            if (Matches(row))
            {
                Rows.Add(row);
            }
        }

        ApplyEmptyStatus();
        NotifyEverything();
    }

    private bool Matches(UserRelationRow row) =>
        _query.Length == 0
        || row.Name.Contains(_query, StringComparison.OrdinalIgnoreCase)
        || row.Handle.Contains(_query, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 按当前账面决定那块空白态说什么。优先级：隐私不可见 &gt; 列表真空 &gt; 搜索没命中。
    /// 隐私那一档是服务端给的定论（2096），不能被"这份名单是空的"盖掉；
    /// 文案就一句「由于对方隐私设置，无法查看对应列表」，不再拆成标题 + 解释两行。
    /// </summary>
    private void ApplyEmptyStatus()
    {
        if (_listHidden)
        {
            SetStatus("由于对方隐私设置，无法查看对应列表", string.Empty, GlyphLock);
            return;
        }

        if (_all.Count == 0)
        {
            // 别人的名单空着，多半不是"这人真没有"，而是隐私/风控——别把话说的太死
            if (ViewingSelf)
            {
                SetStatus(
                    _followers ? "还没有粉丝" : "还没关注任何人",
                    _followers ? "有人关注你之后，会出现在这里" : "关注之后，他们会出现在这里",
                    GlyphPeople);
            }
            else
            {
                SetStatus(
                    "这份名单是空的",
                    _followers ? "还没有人关注对方" : "对方还没有关注任何人",
                    GlyphPeople);
            }

            return;
        }

        if (_query.Length > 0 && Rows.Count == 0)
        {
            SetStatus("没有匹配的用户", "换个名字或抖音号试试", GlyphSearch);
            return;
        }

        SetStatus(string.Empty, string.Empty, GlyphPeople);
    }

    private void SetStatus(string title, string detail, string glyph)
    {
        _statusTitle = title;
        _statusDetail = detail;
        _statusGlyph = glyph;
        Notify(nameof(StatusTitle));
        Notify(nameof(StatusDetail));
        Notify(nameof(StatusDetailVisibility));
        Notify(nameof(StatusGlyph));
        Notify(nameof(StatusVisibility));
    }

    public Task LoadAsync(
        bool followers, string secUserId = "", string ownerNickname = "", RelationListProbe? probe = null)
    {
        _followers = followers;
        _secUserId = secUserId ?? string.Empty;
        _ownerNickname = ownerNickname ?? string.Empty;
        _probe = probe;

        // 关注档没有可翻页的「最早关注」，切过去就回落到综合（见 SortVisibility 上的实测记录）
        if (!followers)
        {
            _earliest = false;
        }

        _gen++;
        Rows.Clear();
        _all.Clear();
        _ids.Clear();
        _nextMaxTime = 0;
        _hasMore = true;
        _total = 0;
        _listHidden = false;   // 换人/换档就重新问一次，别把上一份的"隐私不可见"带过来
        SetStatus(string.Empty, string.Empty, GlyphPeople);
        NotifyEverything();
        return LoadMoreAsync();
    }

    /// <summary>
    /// 第一页：他人主页已经预取过就用那一发（同一枚 Task，没跑完就跟着它等完），不再问服务端第二遍。
    /// 换了排序（<c>source_type=3</c>）时预取那一发按档不对，照常重新取。
    /// 预取判成隐私不可见的，把原文抛回上面的错误分支——那一路接成"由于对方隐私设置，无法查看对应列表"。
    /// </summary>
    private async Task<UserInfoPage> FirstPageAsync()
    {
        if (_nextMaxTime == 0 && !_earliest && _probe is { } probe)
        {
            RelationListProbe.Outcome outcome = await probe.GetAsync(_followers);
            if (outcome.Page is { } seeded)
            {
                return seeded;
            }

            // 隐私是服务端给的定论，照原话抛回错误分支（那边接成一句人话）；
            // 其它错可能只是预取那一发抖了一下，这里再问一次，别把瞬时失败钉死在页面上。
            if (outcome.Hidden)
            {
                throw new InvalidOperationException(
                    outcome.Error.Length > 0 ? outcome.Error : "列表没读回来");
            }
        }

        return await Task.Run(() => _followers
            ? Douyin.Feed.FollowersAsync(_nextMaxTime, PageSize, CancellationToken.None, _earliest ? 3 : 0, _secUserId)
            : Douyin.Feed.FollowingAsync(_nextMaxTime, PageSize, CancellationToken.None, _earliest ? 3 : 0, _secUserId));
    }

    /// <summary>滚到底续页；正在取或没下一页时忽略。</summary>
    public async Task LoadMoreAsync()
    {
        await _loadLock.WaitAsync();
        try
        {
            if (_loading || !_hasMore)
            {
                return;
            }

            int gen = _gen;
            _loading = true;
            Notify(nameof(IsLoading));
            Notify(nameof(LoadingVisibility));

            UserInfoPage page = new([], 0, false, 0);
            string error = string.Empty;
            try
            {
                page = await FirstPageAsync();
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            if (gen != _gen)
            {
                return;
            }

            if (error.Length > 0)
            {
                _hasMore = false;

                // 续页失败：列表已经有内容，不能拿一块居中的空白态把它盖住 —— 走页头那行轻提示
                if (_all.Count > 0)
                {
                    Tip?.Invoke("没能加载更多：" + error);
                    NotifyEverything();
                    return;
                }

                // 第一页就没读回来：隐私那一档服务端给的是人话（2096），接成空白态，别套"列表没读回来"
                if (error.Contains("隐私", StringComparison.Ordinal) || error.Contains("不可见", StringComparison.Ordinal))
                {
                    _listHidden = true;
                    SetStatus("由于对方隐私设置，无法查看对应列表", string.Empty, GlyphLock);
                }
                else
                {
                    SetStatus("列表没读回来", error, GlyphError);
                }

                NotifyEverything();
                return;
            }

            foreach (UserInfo user in page.Items)
            {
                string key = user.Uid.Length > 0 ? user.Uid : user.SecUid;
                if (key.Length == 0 || !_ids.Add(key))
                {
                    continue;
                }

                var row = new UserRelationRow(user, _followers);
                _all.Add(row);

                // 搜索中只把命中的塞进可见这份，避免整表重建（续页时会滚到底，重建会跳）
                if (Matches(row))
                {
                    Rows.Add(row);
                }
            }

            _total = page.Total > 0 ? page.Total : _total;
            _nextMaxTime = page.NextMaxTime;
            _hasMore = page.HasMore && page.NextMaxTime > 0;
            ApplyEmptyStatus();
            NotifyEverything();
        }
        finally
        {
            // 与主页同一口径：作废的请求也要把 loading 放掉，否则续页会永远被挡
            _loading = false;
            Notify(nameof(IsLoading));
            Notify(nameof(LoadingVisibility));
            _loadLock.Release();
        }
    }

    /// <summary>
    /// 行内关注 / 取关（写链 <c>commit/follow/user</c>，与主页同一条）。
    /// **不认回执**：成功后重取一次对方资料、以读回的 <c>follow_status</c> 定按钮（commit 族滞后一拍）；
    /// 读回失败才按本次意图先落账，下次进页面以服务端为准。
    /// </summary>
    public async Task ToggleFollowAsync(UserRelationRow row)
    {
        if (row.Busy)
        {
            return;
        }

        if (Douyin.Feed.LoginVerified != true)
        {
            Tip?.Invoke("先登录再关注");
            return;
        }

        if (row.Uid.Length == 0)
        {
            Tip?.Invoke("这条没带 uid，去对方主页关注");
            return;
        }

        bool follow = !row.IsFollowed;
        row.SetBusy(true);
        try
        {
            bool ok;
            string note;
            try
            {
                (ok, note) = await Task.Run(() => Douyin.Feed.FollowUserAsync(
                    row.Uid, row.SecUid, follow, CancellationToken.None));
            }
            catch (Exception ex)
            {
                ok = false;
                note = "关注没发出去：" + ex.Message;
            }

            if (!ok)
            {
                Tip?.Invoke(note);
                return;
            }

            try
            {
                UserProfile profile = await Task.Run(() => Douyin.Feed.UserProfileOtherAsync(row.SecUid, CancellationToken.None));
                row.SetFollowStatus(profile.FollowStatus);
            }
            catch
            {
                row.SetFollowStatus(follow ? 1 : 0);
            }
        }
        finally
        {
            row.SetBusy(false);
        }
    }

    private void NotifyEverything()
    {
        foreach (string name in Names)
        {
            Notify(name);
        }
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static readonly string[] Names =
    [
        nameof(CountLabel), nameof(CountVisibility), nameof(IsFollowers), nameof(SortLabel), nameof(SortVisibility),
        nameof(HasMore), nameof(IsLoading), nameof(LoadingVisibility),
        nameof(StatusTitle), nameof(StatusDetail), nameof(StatusDetailVisibility),
        nameof(StatusGlyph), nameof(StatusVisibility),
        nameof(IsGrid), nameof(GridVisibility), nameof(ListVisibility), nameof(ViewGlyph),
        nameof(OwnerLabel), nameof(OwnerVisibility),
    ];
}
