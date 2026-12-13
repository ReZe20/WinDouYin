namespace WinDouYin;

/// <summary>
/// 关于页贡献者数据（硬编码，照 WE Tool 的 ContributorsData）。
/// 名单来自本仓 git 历史：ReZe20（作者）+ 两位外部贡献者；
/// ReZe / Reze20 / lijun 是同一人的大小写/昵称变体，不重复列。
/// 头像和主页都用 GitHub 公开形状 https://github.com/&lt;用户名&gt;.png 与 /&lt;用户名&gt;；
/// 用户名由 git 提交名给出（GeraltVitas、Gravity-Chen 在 git 历史里就是这两个拼写），
/// 不额外猜别名。新增贡献者时在这里加一项即可，卡片控件不用动。
/// </summary>
internal static class ContributorsData
{
    public static readonly Models.Contributor[] Main =
    [
        new() { Header = "ReZe20", AvatarSource = "https://github.com/ReZe20.png",
                Badges = "作者", Description = "https://github.com/ReZe20" },
        new() { Header = "GeraltVitas", AvatarSource = "https://github.com/GeraltVitas.png",
                Badges = "", Description = "https://github.com/GeraltVitas" },
        new() { Header = "Gravity-Chen", AvatarSource = "https://github.com/Gravity-Chen.png",
                Badges = "", Description = "https://github.com/Gravity-Chen" },
    ];
}
