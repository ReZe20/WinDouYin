using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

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

    /// <summary>向导安装页卡片用的名字（同 Label，单独留字段给模板绑定）。</summary>
    public string Name { get; set; } = "";

    /// <summary>插件版本号（模板显示成 v1.0.0）。</summary>
    public string Version { get; set; } = "";

    public string VersionLabel => string.IsNullOrWhiteSpace(Version) ? "" : "v" + Version;

    /// <summary>向导卡片说明（宿主写的人话，不直接透出插件 manifest 描述）。</summary>
    public string Description { get; set; } = "该插件没有介绍。";

    /// <summary>当前正在使用这枚插件。</summary>
    public bool IsActive { get; set; }

    public string StateText => IsActive ? "当前正在使用" : "已安装";

    public string Author { get; set; } = "";

    public string TypeLabel { get; set; } = "";

    public string SourceLabel { get; set; } = "";

    public string MetaText
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Author)) parts.Add("作者：" + Author);
            if (!string.IsNullOrWhiteSpace(TypeLabel)) parts.Add(TypeLabel);
            if (!string.IsNullOrWhiteSpace(SourceLabel)) parts.Add(SourceLabel);
            return string.Join(" · ", parts);
        }
    }

    public IReadOnlyList<string> Capabilities { get; set; } = [];

    public Visibility CapabilityVisibility => Capabilities.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>插件自带图标（plugin.json 的 icon 指向的图片）；空就用宿主占位图标。</summary>
    public string IconPath { get; set; } = "";

    public bool HasIcon => !string.IsNullOrWhiteSpace(IconPath);

    public ImageSource? IconSource => HasIcon ? new BitmapImage(new Uri(IconPath)) : null;

    public Visibility IconVisibility => HasIcon ? Visibility.Visible : Visibility.Collapsed;

    public Visibility GlyphVisibility => HasIcon ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>true = 空实现（StubFeed）那一项（菜单图标用断开插头）。</summary>
    public bool IsStub { get; set; }

    private static string KindLabel(string kind) => kind.ToLowerInvariant() switch
    {
        "douyin-backend" or "content-backend" => "内容插件",
        "" => "插件",
        _ => kind,
    };

    private static IReadOnlyList<string> MapCapabilities(IReadOnlyList<string>? keys)
    {
        if (keys is null || keys.Count == 0)
        {
            return [];
        }

        var labels = new List<string>();
        foreach (string key in keys)
        {
            string? label = key.ToLowerInvariant() switch
            {
                "login" => "登录",
                "resources" => "资源获取",
                "nav" => "导航布局",
                "bootstrap" => "自举铸罐",
                "lifecycle" => "生命周期",
                _ => null,
            };
            if (label is not null && !labels.Contains(label))
            {
                labels.Add(label);
            }
        }

        return labels;
    }

    /// <summary>已安装的后端插件 + 空实现（Stub），按扫描顺序排最后是空实现。</summary>
    public static List<BackendPluginChoice> BuildChoices()
    {
        var choices = new List<BackendPluginChoice>();
        string activeId = DouyinBoot.Status is { FromPlugin: true } active ? active.PluginId : "";
        foreach (BackendPluginCandidate candidate in DouyinBoot.ListBackendPlugins())
        {
            choices.Add(new BackendPluginChoice
            {
                Id = candidate.Id,
                Label = candidate.Label,
                Name = candidate.Name,
                Version = candidate.Version,
                IconPath = candidate.IconPath,
                Description = string.IsNullOrWhiteSpace(candidate.Description) ? "该插件没有介绍。" : candidate.Description,
                Author = candidate.Author,
                TypeLabel = KindLabel(candidate.Kind),
                SourceLabel = candidate.SourceLabel,
                Capabilities = MapCapabilities(candidate.Capabilities),
                IsActive = string.Equals(candidate.Id, activeId, StringComparison.OrdinalIgnoreCase),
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
