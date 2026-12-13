namespace WinDouYin.Models;

/// <summary>
/// 关于页贡献者卡片的数据（照 WE Tool 的 Contributor 模型，原出处 BetterLyrics）。
/// Header=名字，Description=主页地址（同时当卡片里的链接文本），
/// AvatarSource=头像图，Badges=名字右侧那串徽章（可空）。
/// </summary>
public class Contributor
{
    public string Header { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string AvatarSource { get; set; } = string.Empty;
    public string Badges { get; set; } = string.Empty;
}
