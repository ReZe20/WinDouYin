namespace WinDouYin.Contracts;

/// <summary>
/// 宿主的标准页面（左侧导航栏可引用的页面 id）。页面实现（XAML/VM）归宿主，插件只引用这些 id；
/// 只增不改（老插件引用的 id 不能改名/删除）。
/// </summary>
public enum StandardPage
{
    Featured,
    ForYou,
    Ai,
    Following,
    Friends,
    Live,
    Series,
    Account,
    Settings,
}

/// <summary>
/// 插件对导航栏的一条布局声明：引用一个标准页面，声明显隐/顺序/标题覆盖/图标覆盖。
/// 插件不能新建页面；没声明的标准页按宿主默认（可见、默认顺序）。
/// </summary>
public sealed record NavEntry(
    StandardPage Page,
    bool Visible = true,
    int Order = 0,
    string? TitleOverride = null,
    string? IconGlyphOverride = null);

/// <summary>
/// 可选能力：取数后端插件声明左侧导航栏布局。
/// 宿主在启动挂载与热切换（<see cref="Douyin.FeedChanged"/>）时读取；不实现或返回空列表 = 宿主默认导航。
/// 账号（Account）/设置（Settings）由宿主钉死可见，插件只能调顺序/标题/图标，不能隐藏它们。
/// </summary>
public interface INavLayoutSource
{
    IReadOnlyList<NavEntry> GetNavLayout();
}
