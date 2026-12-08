using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using WinDouYin.Contracts;
using WinDouYin.Service;

namespace WinDouYin.ViewModels;

/// <summary>
/// 下载对话框里的一档清晰度：<see cref="Label"/> 是档位名（"1080P"），<see cref="Detail"/> 是它下面那行小字
/// （真实像素 · 码率 · 按码率估的体积）。<see cref="Url"/> 是这一档真要下的那条流。
/// </summary>
public sealed record DownloadQualityOption(string Key, string Label, string Url, string Detail);

/// <summary>
/// 「下载视频 / 下载图文」那张对话框的全部界面状态：有哪些档可选、选中了哪一档、存到哪个文件夹、落盘叫什么名字。
/// 界面只读这里（x:Bind），代码不往控件上写字——包括「下载」那颗主按钮能不能按，也是由
/// <see cref="CanDownload"/> 推出来的。
/// </summary>
public sealed partial class DownloadDialogViewModel : ObservableObject
{
    private DownloadDialogViewModel(
        string title, string baseName, string folder, bool isImagePost, IReadOnlyList<string> imageUrls)
    {
        Title = title;
        BaseName = baseName;
        FolderPath = folder;
        IsImagePost = isImagePost;
        ImageUrls = imageUrls;
    }

    /// <summary>对话框标题：「下载视频」/「下载图文」——图文项没有清晰度，标题也不该写视频。</summary>
    public string Title { get; }

    /// <summary>落盘文件名（不含目录、不含扩展名）；实际路径由 <see cref="WinDouYin.Service.DiskSave.UniquePath"/> 去重。</summary>
    public string BaseName { get; }

    /// <summary>图文帖的图片地址（每条已去掉 <c>~live~</c> 后面那半段实况 mp4）；视频项为空。</summary>
    public IReadOnlyList<string> ImageUrls { get; }

    /// <summary>这一条是图文帖：没有清晰度档位，只选保存位置（图数为 0 也仍按图文处理，不误露清晰度）。</summary>
    public bool IsImagePost { get; }

    /// <summary>清晰度那一块摆不摆：图文项整块收起（没有档位可挑），框里只剩保存位置。</summary>
    public bool ShowQuality => !IsImagePost;

    /// <summary>这一条视频能选的档（从高到低）。空表＝报文没给档位数据，只剩「当前播放的那条」。</summary>
    public ObservableCollection<DownloadQualityOption> Options { get; } = [];

    /// <summary>选中的那一档的下标；默认落在「正在播的那条」上，认不出就落第一档（最高）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDownload), nameof(Selected))]
    public partial int SelectedIndex { get; set; }

    /// <summary>保存位置（用户挑的文件夹全路径）。空串＝还没挑，「下载」按不下去。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDownload), nameof(FolderLabel))]
    public partial string FolderPath { get; set; }

    /// <summary>选中的那一档；下标越界（空表、图文）时给 null。</summary>
    public DownloadQualityOption? Selected =>
        SelectedIndex >= 0 && SelectedIndex < Options.Count ? Options[SelectedIndex] : null;

    /// <summary>保存位置那一行显示什么：挑了就是全路径，没挑就一句提示。</summary>
    public string FolderLabel => FolderPath.Length > 0 ? FolderPath : "还没选保存位置";

    /// <summary>落盘文件名的预览：视频是带扩展名的文件名，图文是「标题 - id（共 N 张图片）」。</summary>
    public string FileName => IsImagePost
        ? BaseName + "（共 " + ImageUrls.Count + " 张图片）"
        : BaseName + ".mp4";

    /// <summary>「下载」能不能按：挑了文件夹，且（图文有图 / 视频有档可选）。</summary>
    public bool CanDownload => FolderPath.Length > 0 && (IsImagePost || Selected is not null);

    /// <summary>
    /// 按这条视频的档位表现搭一份：档位表里有几档就摆几档；正在播的那条流不在表里（缓存地址、默认流对不上）
    /// 也补一档「当前播放」，免得用户想存的就是手上这一条却没得选。
    /// </summary>
    /// <param name="qualities">舞台绑进来的档位表（没有就是 <see cref="VideoQualitySet.Empty"/>）。</param>
    /// <param name="playingUrl">正在播的那条流地址；空串时退到 <paramref name="sourceUrl"/>。</param>
    /// <param name="sourceUrl">feed 下发的默认流地址。</param>
    /// <param name="durationMs">时长（毫秒）：用来按码率估体积；0 = 估不出来，那一项就不摆。</param>
    /// <param name="title">正文；空则用 <paramref name="fallback"/>（作者名）起名。</param>
    /// <param name="tail">文件名尾巴（视频 id），防重名。</param>
    /// <param name="rememberedFolder">上次存过的文件夹；空则退到系统「视频」目录。</param>
    /// <param name="originalBytes">原画那条流的总长（已探测时给，0 = 没探到，小字改报「体积可能非常大」）。</param>
    public static DownloadDialogViewModel ForVideo(
        VideoQualitySet? qualities,
        string playingUrl,
        string? sourceUrl,
        int durationMs,
        string? title,
        string? fallback,
        string? tail,
        string? rememberedFolder,
        long originalBytes = 0)
    {
        string url = playingUrl.Length > 0 ? playingUrl : sourceUrl ?? string.Empty;
        var vm = new DownloadDialogViewModel(
            "下载视频",
            DiskSave.SafeBaseName(title ?? string.Empty, fallback ?? "抖音视频", tail ?? string.Empty),
            DefaultFolder(rememberedFolder),
            false,
            []);

        foreach (VideoQuality tier in qualities?.Items ?? [])
        {
            if (tier.Url.Length == 0)
            {
                continue;
            }

            vm.Options.Add(new DownloadQualityOption(
                tier.Key,
                tier.Label,
                tier.Url,
                tier.Key == VideoQuality.OriginalKey
                    ? OriginalDetail(originalBytes)
                    : DetailOf(tier.Width, tier.Height, tier.BitRate, durationMs)));
        }

        int current = -1;
        for (int i = 0; i < vm.Options.Count; i++)
        {
            if (vm.Options[i].Url == url)
            {
                current = i;
                break;
            }
        }
        if (url.Length > 0 && current < 0)
        {
            // 正在播的那条不在档位表里（地址被缓存改写、或默认流对不上任何一档）：照样给它一席之地。
            vm.Options.Add(new DownloadQualityOption(
                "current", "当前播放", url, "就是现在放着的这一条"));
            current = vm.Options.Count - 1;
        }

        // 没命中"正在播"时别默认落到第 0 项——原画排在最前，那等于把"下载"默认指到几 GB 的原片上。
        if (current < 0)
        {
            for (int i = 0; i < vm.Options.Count; i++)
            {
                if (vm.Options[i].Key != VideoQuality.OriginalKey)
                {
                    current = i;
                    break;
                }
            }
        }

        vm.SelectedIndex = current >= 0 ? current : 0;
        return vm;
    }

    /// <summary>原画那一档的小字：明说它是原始上传文件；探到总长就报出来，否则只提醒可能很大。</summary>
    private static string OriginalDetail(long bytes) =>
        bytes > 0 ? "原始上传文件 · " + ByteSize.Format(bytes) : "原始上传文件 · 体积可能非常大";

    /// <summary>
    /// 图文帖：<c>Play</c> 是 <c>imagepost://url1|url2…</c>，没有清晰度档位可挑，也不存在「哪一档」的问题；
    /// 这里把图拆出来逐张存，对话框的清晰度整块收起，只让用户选保存位置。
    /// </summary>
    public static DownloadDialogViewModel ForImagePost(
        string play, string? title, string? fallback, string? tail, string? rememberedFolder)
    {
        const string scheme = "imagepost://";
        var images = new List<string>();
        string payload = play.StartsWith(scheme, StringComparison.Ordinal) ? play[scheme.Length..] : play;
        foreach (string raw in payload.Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            string url = raw;

            // 实况图在地址尾上挂了一段 ~live~<mp4>：存图只要前半段，最后那几个字节不该进文件名。
            int live = url.IndexOf("~live~", StringComparison.Ordinal);
            if (live >= 0)
            {
                url = url[..live];
            }

            if (url.Length > 0)
            {
                images.Add(url);
            }
        }

        return new DownloadDialogViewModel(
            "下载图文",
            DiskSave.SafeBaseName(title ?? string.Empty, fallback ?? "抖音图文", tail ?? string.Empty),
            DefaultFolder(rememberedFolder),
            true,
            images);
    }

    /// <summary>上次存过的目录还在就沿用，否则退到系统「视频」目录；两样都没有就留空，等用户挑。</summary>
    private static string DefaultFolder(string? remembered)
    {
        if (!string.IsNullOrWhiteSpace(remembered) && Directory.Exists(remembered))
        {
            return remembered;
        }

        string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        return Directory.Exists(videos) ? videos : string.Empty;
    }

    /// <summary>那行小字：真实像素 · 码率 · 估算体积；哪一项缺就整项不摆。</summary>
    private static string DetailOf(int width, int height, int bitRate, int durationMs)
    {
        List<string> parts = [];
        if (width > 0 && height > 0)
        {
            parts.Add(width.ToString(CultureInfo.InvariantCulture) + " × " + height.ToString(CultureInfo.InvariantCulture));
        }

        if (bitRate > 0)
        {
            parts.Add(bitRate >= 1_000_000
                ? (bitRate / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture) + " Mbps"
                : Math.Round(bitRate / 1000.0).ToString("0", CultureInfo.InvariantCulture) + " Kbps");

            // 体积按「码率 × 时长」估：只是给用户一个量级概念，标个「约」字，别当承诺。
            if (durationMs > 0)
            {
                double bytes = bitRate / 8.0 * (durationMs / 1000.0);
                parts.Add("约 " + (bytes / 1048576.0).ToString("0.#", CultureInfo.InvariantCulture) + " MB");
            }
        }

        return parts.Count > 0 ? string.Join(" · ", parts) : "这一档没给参数";
    }
}
