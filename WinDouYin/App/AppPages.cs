using WinDouYin.Views;

namespace WinDouYin;

public sealed record AppPage(string Tag, string TitleKey, Type PageType, string Glyph, bool SelfProfile = false)
{
    /// <summary>界面显示名：每次取值都按当前显示语言从 resw 解析，供下拉/标题绑定。</summary>
    public string DisplayName => Strings.Get(TitleKey);
}

public static class AppPages
{
    // 顺序即"启动页面"下拉里的顺序；不含设置页本身
    public static readonly IReadOnlyList<AppPage> StartupChoices =
    [
        new("Featured", "Nav_Featured", typeof(FeaturedPage), "\uE8E1"),
        new("ForYou", "Nav_ForYou", typeof(ForYouPage), "\uE735"),
        new("Ai", "Nav_Ai", typeof(AiPage), "\uE99A"),
        new("Following", "Nav_Following", typeof(FollowingPage), "\uE8FA"),
        new("Friends", "Nav_Friends", typeof(FriendsPage), "\uE716"),
        new("Live", "Nav_Live", typeof(LivePage), "\uE7F4"),
        new("Series", "Nav_Series", typeof(SeriesPage), "\uE955"),
        // 本人主页：不只换页名，进去还要先补自己的 sec_uid，导航时按 SelfProfile 走 OpenSelf
        new("Account", "Nav_Account", typeof(UserProfilePage), "\uE8D4", SelfProfile: true),
    ];

    public static AppPage? Find(string? tag) =>
        tag is null ? null : StartupChoices.FirstOrDefault(p => p.Tag == tag);
}
