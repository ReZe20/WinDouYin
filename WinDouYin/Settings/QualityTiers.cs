using WinDouYin.Contracts;

namespace WinDouYin;

/// <summary>
/// 设置页那枚「默认播放画质」滑杆停的档位表：<b>下标 ↔ 档位键</b>的唯一换算处。
/// 下标 0..5 = 540 / 720 / 1080 / 1440 / 2160 / 原画（从左到右，低到高），全是写死的档；
/// 这条视频没有选中的档时按 <see cref="QualityFallbacks"/> 的方向找最接近的一档（见 <c>MfStageControl.PickKey</c>）。
///
/// 那几档的键与面板上那枚「清晰度」菜单（<c>MfStageControl.xaml</c> 里那几行死档位表）逐字相同，
/// 落盘处也只有一个：settings.json 的 <c>QualityKey</c>。设置页这枚滑杆不另存一份——播放中在菜单里换档、
/// 在设置里拖滑杆、新开一条视频照着挑流，读写的都是同一格。
///
/// 末位 <c>"original"</c> 是原始上传文件（见 <c>VideoQuality.OriginalKey</c>）：流量可能是转码档的
/// 十倍以上，所以出厂默认**不**落在它身上。
/// </summary>
public static class QualityTiers
{
    /// <summary>出厂默认档＝最高那一档转码（2160）；这条视频没有它时按退让方向挑最接近的一档。</summary>
    public const string DefaultKey = "2160";

    /// <summary>旧配置里的两个自适应档键：滑杆上已经没有它们，读盘时并到两端。</summary>
    private const string LegacyMaxKey = "max";
    private const string LegacyMinKey = "min";

    /// <summary>滑杆最大下标（<see cref="Keys"/> 的末位）。VM 把它交出去当 Slider 的 Maximum，别在两处各写一个数。</summary>
    public static double MaxIndex => Keys.Count - 1;

    /// <summary>下标 → 档位键（顺序＝滑杆从左到右，低到高；末位是原画）。</summary>
    public static readonly IReadOnlyList<string> Keys =
        ["540", "720", "1080", "1440", "2160", VideoQuality.OriginalKey];

    /// <summary>
    /// 盘上读回来的值收敛到这张表：空串（老默认）与旧的 <c>max</c> 落默认档，旧的 <c>min</c> 落最低档；
    /// 认不出来的值（手改的 json、以后删掉的档）也按默认档走。收敛放在读盘那一拍
    /// （<c>AppSettingsViewModel.LoadFrom</c>），卡面那行字与实际挑流才不会说两样话。
    /// </summary>
    public static string Normalize(string? key)
    {
        string want = (key ?? string.Empty).Trim();
        if (want.Length == 0 || want == LegacyMaxKey)
        {
            return DefaultKey;
        }

        if (want == LegacyMinKey)
        {
            return Keys[0];
        }

        for (int i = 0; i < Keys.Count; i++)
        {
            if (string.Equals(Keys[i], want, StringComparison.Ordinal))
            {
                return want;
            }
        }

        return DefaultKey;
    }

    /// <summary>档位键 → 下标：先按 <see cref="Normalize"/> 收敛，所以空串与脏值都落在默认档那一格。</summary>
    public static double IndexOf(string? key)
    {
        string want = Normalize(key);
        for (int i = 0; i < Keys.Count; i++)
        {
            if (string.Equals(Keys[i], want, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return MaxIndex;
    }

    /// <summary>下标 → 档位键：四舍五入后夹在表内（拖动时过来的值带浮点尾巴，2.0000001 与 1.9999999 得落在同一档）。</summary>
    public static string KeyAt(double index)
    {
        int i = (int)Math.Round(double.IsFinite(index) ? index : MaxIndex, MidpointRounding.AwayFromZero);
        return Keys[Math.Clamp(i, 0, Keys.Count - 1)];
    }

    /// <summary>下标那一档的显示名（滑杆气泡与卡面那行字共用这一处）：540P … 2160P / 原画。</summary>
    public static string LabelAt(double index)
    {
        string key = KeyAt(index);
        return key == VideoQuality.OriginalKey ? "原画" : key + "P";
    }

    /// <summary>键那一档的显示名：卡面那行字按盘上/面板里的键取（与 <see cref="LabelAt(double)"/> 同一出处）。</summary>
    public static string LabelOf(string? key) => LabelAt(IndexOf(key));
}
