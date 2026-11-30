namespace WinDouYin.Contracts;

/// <summary>
/// 直播间的一档清晰度：<see cref="Key"/> 是服务端 <c>stream_data</c> 的档位名
/// （<c>origin / uhd / hd / sd / ld / md</c>，旧回包兜底时是 <c>FULL_HD1 / HD1 / SD1 / SD2</c>），
/// <see cref="Label"/> 是菜单上写的中文，<see cref="Url"/> 是直接能喂播放器的 HLS。
/// <see cref="Codec"/> 是 <c>sdk_params.VCodec</c>（h264/h265），MF 回退档据此跳过 HEVC；
/// <see cref="Bitrate"/> 是 <c>sdk_params.vbitrate</c>（bps，仅诊断/排序参考，不参与档位高低判断——
/// origin 可能是低码率的 H.265，档位高低看 <see cref="Level"/>）。
/// </summary>
public sealed record LiveQuality(
    string Key, string Label, string Url, string Codec = "", long Bitrate = 0, string Resolution = "",
    int Level = 0);
