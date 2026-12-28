using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinDouYin;

/// <summary>
/// 插件目录里 <c>plugin.json</c> 的形状。发现和校验只认这一份声明；真正的实现能力
/// （<see cref="WinDouYin.Contracts.IDouyinPlugin"/>/<see cref="WinDouYin.Contracts.IDouyinFeed"/>）
/// 在插件程序集里，由 <see cref="EntryType"/> 指名的 public 类型承载。
/// </summary>
public sealed class PluginManifest
{
    /// <summary>插件目录名（也是 <c>plugins\&lt;id&gt;\</c> 的子目录名）：只认小写字母/数字/点/横线/下划线。</summary>
    public string Id { get; set; } = "";

    /// <summary>插件种类。目前只认 <see cref="PluginHost.BackendKind"/>（取数后端）。</summary>
    public string Kind { get; set; } = "";

    public string Name { get; set; } = "";

    public string Version { get; set; } = "";

    public string? Author { get; set; }

    public string? Description { get; set; }

    /// <summary>可选：插件目录里的图标图片（相对路径，png/jpg/ico）；没有或找不到就用宿主占位图标。</summary>
    public string? Icon { get; set; }

    /// <summary>可选：插件能力标签（如 login / resources / nav），给界面显示徽标用。</summary>
    public string[]? Capabilities { get; set; }

    /// <summary>插件目录里的入口程序集文件名（不许带路径分隔符）。</summary>
    public string Assembly { get; set; } = "";

    /// <summary>入口程序集里实现 <see cref="WinDouYin.Contracts.IDouyinPlugin"/> 的 public 类型全名。</summary>
    public string EntryType { get; set; } = "";
}

/// <summary>plugin.json 的源生成序列化上下文（AOT/裁剪安全；不依赖反射序列化）。</summary>
[JsonSerializable(typeof(PluginManifest))]
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
internal sealed partial class PluginJsonContext : JsonSerializerContext;
