namespace WinDouYin.Contracts;

/// <summary>
/// 一档清晰度：<c>Key</c> 是档位标识、<c>Label</c> 是界面上的字面（"1080P"）、<c>Url</c> 是这一档自己的播放地址。
/// <c>BitRate</c>（bps）与 <c>Width</c>/<c>Height</c>（这一档 play_addr 声明的画面像素）都出自同一条流，
/// 详情页那两枚标签就是拿「正在播的那条地址」把这一整组认出来；0 = 报文没给。
/// 这是 <c>NativeQuality</c> 的开源对面——档位从接口哪一格摊平而来属于取数层，界面只认这几样。
/// <para><see cref="OriginalKey"/> 是「原画」那一档的固定键：它不是 <c>bit_rate[]</c> 里的转码档，
/// 而是原始上传文件（`iesdouyin play?ratio=default`），由取数层插在档位表**最前**。</para>
/// </summary>
public sealed record VideoQuality(string Key, string Label, string Url, int BitRate = 0, int Width = 0, int Height = 0)
{
    /// <summary>
    /// 「原画」档的键。数字键（"1080"…）是平台转码档，这个不是数字——凡按"非数字键"回落的逻辑
    /// （如舞台的 <c>PickKey</c>）都要先认出它。
    /// </summary>
    public const string OriginalKey = "original";
}

/// <summary>
/// 一条视频能播的档（从高到低）+ 默认流现在是哪一档。
/// <c>DefaultKey</c> 空串表示对不上（菜单就别勾任何东西）。
/// </summary>
public sealed record VideoQualitySet(IReadOnlyList<VideoQuality> Items, string DefaultKey)
{
    /// <summary>没有档位数据（图文帖、老报文）：菜单全置灰，只放下发的那条。</summary>
    public static readonly VideoQualitySet Empty = new([], string.Empty);
}
