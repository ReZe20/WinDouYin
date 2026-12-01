#if HAS_UNO
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Xml.Linq;
#else
using Microsoft.Windows.ApplicationModel.Resources;
#endif

namespace WinDouYin;

/// <summary>
/// 本地化字符串入口。键与值都在 <c>Strings/zh-CN/Resources.resw</c> 里，两个档共用同一份 resw，
/// 本文件不为 Linux 另立一份文案。
///
/// 差异只在装载器：
///   · WinUI 3 档：Windows App SDK 的 <c>Microsoft.Windows.ApplicationModel.Resources.ResourceLoader</c>，
///     原样一行 <c>Loader.GetString(key)</c>——本文件对这个档**没有任何行为改动**（下面 "取不到回键名"
///     那条兜底是 Uno 档自己的，WinUI 档连它都没有）。
///   · Uno 的 Skia 档：读不读得到 PRI 是另一回事，<c>Windows.ApplicationModel.Resources.ResourceLoader</c>
///     这一枚在 Uno 6.7.135 上构造即抛（内部 <c>Windows.Globalization.ApplicationLanguages</c> 的类型初始化
///     失败，实测记录在 <c>WinDouYin.Uno/Evidence/resw-resource-loader-2026-10-22.txt</c>）；
///     <c>ResourceManager.Current</c> 直接是 NotImplementedException。同档的 x:Uid 自动本地化走的是 Uno
///     内部那条路，实测是通的，所以这里只补 <c>Strings.Get</c> 这 7 处代码取串的路：把头工程嵌进来的
///     同一份 resw 当纯 XML 读成一张表。读不出来就回键名——界面宁可露出 key，也不许把异常抛在绑定上。
/// </summary>
public static class Strings
{
#if HAS_UNO
    /// <summary>resw 以 <c>EmbeddedResource</c> 嵌进本程序集时用的逻辑名（见头工程 csproj）。</summary>
    private const string ReswLogicalName = "WinDouYin.Strings.zh-CN.Resources.resw";

    private static readonly Dictionary<string, string> Table = Load();

    public static string Get(string key)
    {
        if (Table.TryGetValue(key, out string? text))
        {
            return text;
        }

        // WinUI 档的取串点用 "/" 表示 resw 里的点分子树（如 Settings_PresetNameDialog/Title），
        // Uno 这张表按原始 name 存键，这里补一次分隔符换算，两档共用同一批调用点。
        return Table.TryGetValue(key.Replace('/', '.'), out text) ? text : key;
    }

    /// <summary>
    /// resw 就是 <c>&lt;data name="X"&gt;&lt;value&gt;…&lt;/value&gt;&lt;/data&gt;</c> 的普通 XML，
    /// 这里只取 name/value 两样，注释与 mimetype 一律不管。整段包在 try 里：
    /// 资源读不出来时 Get 仍要返回键名，而不是让静态初始化把类型永久打成 UninitializedMessageException。
    /// </summary>
    private static Dictionary<string, string> Load()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ReswLogicalName);
            if (stream is null)
            {
                return map;
            }

            foreach (XElement data in XDocument.Load(stream).Root?.Elements("data") ?? [])
            {
                string name = (string?)data.Attribute("name") ?? string.Empty;
                string value = (string?)data.Element("value") ?? string.Empty;
                if (name.Length > 0 && value.Length > 0)
                {
                    map[name] = value;
                }
            }
        }
        catch (Exception)
        {
            map.Clear();
        }

        return map;
    }
#else
    private static readonly ResourceLoader Loader = new();

    public static string Get(string key)
    {
        try
        {
            return Loader.GetString(key);
        }
        catch
        {
            // resw 里带点的名字（x:Uid 那一族）在资源表里是"子树 + 子项"，
            // ResourceLoader.GetString 按字面找不到会抛 hresult_error（2026-10-29 实测）。
            // 界面宁可露出键名，也不许把异常抛在绑定上——与 Uno 分支同一条口径。
            return key;
        }
    }
#endif
}
