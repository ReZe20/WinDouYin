namespace WinDouYin.Models;

/// <summary>
/// 顶栏菜单与设置 → 关于下拉共用的一行候选：一枚已安装的后端插件，或空实现（stub）。
/// 菜单里不显示插件文件目录，用图标区分插件/空实现；当前生效项由 WinUI 控件自己的选中态表示，不往文字里塞记号。
/// </summary>
public sealed class BackendPluginChoice
{
    /// <summary>插件 id（空实现为 <see cref="WinDouYin.DouyinBoot.StubId"/>），切换时传给 <c>DouyinBoot.SwitchBackendAsync</c>。</summary>
    public string Id { get; set; } = "";

    /// <summary>显示的名字（插件显示名）。</summary>
    public string Label { get; set; } = "";

    /// <summary>true = 空实现（StubFeed）那一项（菜单图标用断开插头）。</summary>
    public bool IsStub { get; set; }

    /// <summary>已安装的后端插件 + 空实现（Stub），按扫描顺序排最后是空实现。</summary>
    public static List<BackendPluginChoice> BuildChoices()
    {
        var choices = new List<BackendPluginChoice>();
        foreach (BackendPluginCandidate candidate in DouyinBoot.ListBackendPlugins())
        {
            choices.Add(new BackendPluginChoice
            {
                Id = candidate.Id,
                Label = candidate.Label,
            });
        }

        choices.Add(new BackendPluginChoice
        {
            Id = DouyinBoot.StubId,
            Label = Strings.Get("Settings_AboutBackendStub"),
            IsStub = true,
        });
        return choices;
    }
}
