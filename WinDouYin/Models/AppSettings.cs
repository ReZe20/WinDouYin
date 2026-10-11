namespace WinDouYin.Models;

/// <summary>
/// 唯一持久化模型：属性名即 settings.json 的键，改名要配套迁移。
/// </summary>
public class AppSettings
{
    /// <summary>配置结构版本号，破坏性变更时递增并在迁移里补步骤。</summary>
    public int Version { get; set; } = 1;

    /// <summary>启动页面 Tag，取值见 <see cref="AppPages.StartupChoices"/>。</summary>
    public string StartupPage { get; set; } = "Featured";
}
