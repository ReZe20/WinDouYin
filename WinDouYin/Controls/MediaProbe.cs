using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using WinDouYin.Contracts;

namespace WinDouYin.Controls;

/// <summary>
/// 媒体参数：直接读**容器头**，不问播放器、不看后端、不发新接口请求。
/// <para>视频那条 mp4：在 <c>moov</c> 里同时摊出音轨与视频轨——音轨走
/// <c>moov/trak/mdia/hdlr(soun)/minf/stbl/stsd</c> 的音频 sample entry
/// （<c>mp4a</c> + <c>esds</c>/<c>btrt</c>）拿编码、采样率、声道、平均码率；视频轨走
/// <c>moov/trak/mdia/hdlr(vide)/minf/stbl/stsd</c> 的视频 sample entry
/// （<c>avc1/avc3</c>、<c>hvc1/hev1</c>、<c>av01</c> …）拿压缩方式与 profile/level。</para>
/// <para>图文/文章那条 BGM 是独立 mp3：读第一帧帧头（跳过 ID3v2）拿 MPEG 版本/层、采样率、码率、
/// 声道模式；遇到 Xing/Info 且知道文件总长时按帧数换平均码率（VBR 不再报成第一帧的 CBR 值）。</para>
/// <para>只发两三次很小的 Range 请求（头 128KB，moov 在尾或更大时再补一段），
/// 带的是取流那一套头 <c>Douyin.Feed.ApplyMediaHeaders</c>；两档平台共用这一份，
/// 因为 WinRT MediaPlayer 的 PlaybackSession 根本不暴露音频/视频编码格式，而 MF 软解/VLC
/// 只有各自的实验档才有。</para>
/// </summary>
internal static class MediaProbe
{
    /// <summary>一首/一条流的音频规格。<c>BitRate</c> 是 bps；取不到的项留 0。</summary>
    public sealed record AudioFormat(string Codec, int SampleRate, int Channels, int BitRate)
    {
        /// <summary>详情页那一行的字面：「AAC-LC · 44.1 kHz · 2ch · 128 kbps」。</summary>
        public string Describe()
        {
            List<string> parts = [Codec];
            if (SampleRate > 0)
            {
                parts.Add((SampleRate / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " kHz");
            }

            if (Channels > 0)
            {
                parts.Add(Channels == 1 ? "单声道" : Channels + "ch");
            }

            if (BitRate > 0)
            {
                parts.Add(BitRate >= 1000
                    ? (BitRate / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " kbps"
                    : BitRate + " bps");
            }

            return string.Join(" · ", parts);
        }
    }

    /// <summary>
    /// 一条视频流的压缩方式：<c>Codec</c> 是常见名（H.264 / H.265 / AV1 …），
    /// <c>Profile</c>/<c>Level</c> 是容器里 avcC/hvcC/av1C 报的档位（取不到为空）。
    /// </summary>
    public sealed record VideoFormat(string Codec, string Profile, string Level, int Width, int Height)
    {
        /// <summary>详情页那一行的字面：「H.264 · High@L4.0」。</summary>
        public string Describe()
        {
            string detail = Profile;
            if (Level.Length > 0)
            {
                detail = detail.Length > 0 ? detail + "@" + Level : Level;
            }

            return detail.Length > 0 ? Codec + " · " + detail : Codec;
        }
    }

    /// <summary>一次容器探测的结果：音轨与视频轨各一份，缺哪个就是 null。</summary>
    public sealed record ProbeResult(AudioFormat? Audio, VideoFormat? Video);

    /// <summary>详情页要的两行：解析不出来给空串（那一行就不摆）。</summary>
    public sealed record Details(string Audio, string Video);

    private const int HeadBytes = 128 * 1024;
    private const int MaxMoovBytes = 2 * 1024 * 1024;

    private static readonly HttpClient Http = new();

    public static async Task<Details> DescribeAsync(string url, CancellationToken ct)
    {
        ProbeResult? result = await ProbeAsync(url, ct).ConfigureAwait(false);
        return new Details(
            result?.Audio?.Describe() ?? string.Empty,
            result?.Video?.Describe() ?? string.Empty);
    }

    public static async Task<ProbeResult?> ProbeAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        Slice? head = await FetchAsync(url, 0, HeadBytes, ct).ConfigureAwait(false);
        if (head is null)
        {
            return null;
        }

        return IsMp4(head.Data)
            ? await Mp4Async(url, head, ct).ConfigureAwait(false)
            : new ProbeResult(ParseMp3(head.Data, head.Total), null);
    }

    /// <summary>
    /// 只问一条流的总长（原画体积用）：发一发 <c>Range: bytes=0-0</c>，读 <c>Content-Range</c> 的总长，
    /// 不读正文、不落任何缓存。返回 0 = 问不出来（调用方就不摆体积那一行）。
    /// 与 <see cref="FetchAsync"/> 同一套头（UA/Referer/Cookie），iesdouyin 的 play 302 由 HttpClient 跟随。
    /// </summary>
    public static async Task<long> ProbeTotalAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return 0;
        }

        try
        {
            WinDouYin.Contracts.ResourceResponse? viaPlugin = await WinDouYin.Service.ResourceFetcher.TryOpenAsync(
                WinDouYin.Contracts.ResourceKind.VideoStream, url, 0, 0, ct).ConfigureAwait(false);
            if (viaPlugin is not null)
            {
                await using Stream pluginStream = viaPlugin.Content;
                return viaPlugin.TotalLength ?? viaPlugin.ContentLength ?? 0;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            Douyin.Feed.ApplyMediaHeaders(request);
            request.Headers.Range = new RangeHeaderValue(0, 0);

            using HttpResponseMessage response = await Http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return 0;
            }

            // 206 时总长在 Content-Range；个别节点对 0-0 回 200 且不带 Content-Range，才退 Content-Length
            return response.Content.Headers.ContentRange?.Length
                ?? response.Content.Headers.ContentLength
                ?? 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MfLog.Write("probe: 原画总长探测失败 " + ex.GetType().Name + " · " + ex.Message);
            return 0;
        }
    }

    // ===== 取字节：只取头/尾那几小段 =====

    private sealed record Slice(byte[] Data, long Total);

    private static async Task<Slice?> FetchAsync(string url, long from, int count, CancellationToken ct)
    {
        WinDouYin.Contracts.ResourceResponse? viaPlugin = await WinDouYin.Service.ResourceFetcher.TryOpenAsync(
            WinDouYin.Contracts.ResourceKind.VideoStream, url, from, from + count - 1, ct).ConfigureAwait(false);
        if (viaPlugin?.Content is not null)
        {
            long totalVia = viaPlugin.TotalLength ?? -1;
            await using Stream pluginBody = viaPlugin.Content;
            byte[] pluginBuffer = new byte[count];
            int pluginRead = 0;
            while (pluginRead < count)
            {
                int n = await pluginBody.ReadAsync(pluginBuffer.AsMemory(pluginRead, count - pluginRead), ct).ConfigureAwait(false);
                if (n <= 0)
                {
                    break;
                }
                pluginRead += n;
            }
            return new Slice(pluginRead == count ? pluginBuffer : pluginBuffer[..pluginRead], totalVia);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        Douyin.Feed.ApplyMediaHeaders(request);
        request.Headers.Range = new RangeHeaderValue(from, from + count - 1);

        // 只等响应头：万一 CDN 不理 Range 回整个文件，也只读前面 count 个字节就断开，不把整条视频拉下来
        using HttpResponseMessage response = await Http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent && response.StatusCode != HttpStatusCode.OK)
        {
            return null;
        }

        long total = response.Content.Headers.ContentRange?.Length ?? -1;
        await using Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        byte[] buffer = new byte[count];
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await body.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        if (read == 0)
        {
            return null;
        }

        if (read < buffer.Length)
        {
            Array.Resize(ref buffer, read);
        }

        return new Slice(buffer, total);
    }

    // ===== mp4：找 moov 里的音轨与视频轨 =====

    private static bool IsMp4(byte[] d) => d.Length >= 12 && TypeAt(d, 4) == "ftyp";

    private static async Task<ProbeResult?> Mp4Async(string url, Slice head, CancellationToken ct)
    {
        byte[] data = head.Data;
        if (!FindBox(data, 0, data.Length, "moov", out int boxStart, out int payload, out int boxEnd, out long size))
        {
            // faststart 的 moov 一般在文件最前；没有就是落在 mdat 后面，去尾部找
            if (head.Total <= HeadBytes)
            {
                return null;
            }

            long tailFrom = Math.Max(0, head.Total - HeadBytes);
            Slice? tail = await FetchAsync(url, tailFrom, HeadBytes, ct).ConfigureAwait(false);
            if (tail is null)
            {
                return null;
            }

            data = tail.Data;
            // 尾部这一刀是从 mdat 中间切进来的，起点不是 box 边界，不能照 head 那样从 0 顺序扫。
            // 直接找 "moov" 这枚 fourcc，回退 4 字节读它自己的 size 重建整枚 box。
            if (!FindMoovByMarker(data, out boxStart, out payload, out boxEnd, out size))
            {
                return null;
            }
        }
        else if (boxEnd > data.Length)
        {
            // moov 比头 128KB 大：按它自己报的 size 单独补一段，不把整个 mdat 拖回来
            if (size <= 0 || size > MaxMoovBytes)
            {
                return null;
            }

            Slice? full = await FetchAsync(url, boxStart, (int)size, ct).ConfigureAwait(false);
            if (full is null || full.Data.Length < size)
            {
                return null;
            }

            data = full.Data;
            payload -= boxStart;      // 换成补读那一段里的相对偏移
            boxEnd -= boxStart;
        }

        return ParseMoov(data, payload, Math.Min(boxEnd, data.Length));
    }

    /// <summary>
    /// 尾部切片里找 moov：这段是从文件中间切进来的，起点不在 box 边界，只能认 fourcc 再回退读 size。
    /// 顺手校一下大小与边界，免得把 mdat 里碰巧出现的 "moov" 四个字节当成一枚 box。
    /// </summary>
    private static bool FindMoovByMarker(byte[] d,
        out int boxStart, out int payloadStart, out int boxEnd, out long declared)
    {
        for (int i = 4; i + 4 <= d.Length; i++)
        {
            if (d[i] != (byte)'m' || d[i + 1] != (byte)'o' || d[i + 2] != (byte)'o' || d[i + 3] != (byte)'v')
            {
                continue;
            }

            int start = i - 4;
            long size = U32(d, start);
            if (size < 16 || size > MaxMoovBytes || start + size > d.Length)
            {
                continue;
            }

            boxStart = start;
            payloadStart = i + 4;
            boxEnd = start + (int)size;
            declared = size;
            return true;
        }

        boxStart = payloadStart = boxEnd = 0;
        declared = 0;
        return false;
    }

    /// <summary>
    /// moov → 逐条 trak：handler 是 soun 的取音频 sample entry，handler 是 vide 的取视频 sample entry。
    /// 两条轨互不依赖，缺哪条都能把另一条带出来。
    /// </summary>
    private static ProbeResult? ParseMoov(byte[] d, int from, int to)
    {
        AudioFormat? audio = null;
        VideoFormat? video = null;
        int pos = from;
        while (NextBox(d, ref pos, to, out string type, out _, out int ps, out int pe, out _))
        {
            if (type != "trak" || pe > to)
            {
                continue;
            }

            if (!FindBox(d, ps, pe, "mdia", out _, out int mdiaS, out int mdiaE, out _)
                || mdiaE > to)
            {
                continue;
            }

            if (!FindBox(d, mdiaS, mdiaE, "hdlr", out _, out int hdlrS, out int hdlrE, out _)
                || hdlrE - hdlrS < 12)
            {
                continue;
            }

            string handler = TypeAt(d, hdlrS + 8);
            if (handler != "soun" && handler != "vide")
            {
                continue;
            }

            if (!FindBox(d, mdiaS, mdiaE, "minf", out _, out int minfS, out int minfE, out _)
                || !FindBox(d, minfS, minfE, "stbl", out _, out int stblS, out int stblE, out _)
                || !FindBox(d, stblS, stblE, "stsd", out _, out int stsdS, out int stsdE, out _))
            {
                continue;
            }

            if (handler == "soun" && audio is null)
            {
                audio = ParseAudioStsd(d, stsdS, Math.Min(stsdE, to));
            }
            else if (handler == "vide" && video is null)
            {
                video = ParseVideoStsd(d, stsdS, Math.Min(stsdE, to));
            }

            if (audio is not null && video is not null)
            {
                break;
            }
        }

        return audio is null && video is null ? null : new ProbeResult(audio, video);
    }

    // ===== mp4：音频 sample entry（mp4a / esds / btrt） =====

    /// <summary>stsd → 第一枚音频 sample entry（mp4a / esds / btrt）。</summary>
    private static AudioFormat? ParseAudioStsd(byte[] d, int from, int to)
    {
        if (to - from < 16)
        {
            return null;
        }

        int entry = from + 8;   // full box 的 version/flags 4 + entry_count 4
        long entrySize = U32(d, entry);
        if (entrySize < 36 || entry + entrySize > to)
        {
            return null;
        }

        int entryEnd = entry + (int)entrySize;
        string kind = TypeAt(d, entry + 4);
        int s = entry + 8;
        int codecObject = 0;
        int channels = 0;
        int sampleRate = 0;
        int bitRate = 0;
        int ascObject = 0;
        int ascFreq = 0;
        int ascChannels = 0;

        if (kind == "mp4a" && entryEnd - s >= 28)
        {
            // AudioSampleEntry：6 reserved + 2 data_ref + 8 reserved + 2 channels + 2 sampleSize
            // + 2 pre_defined + 2 reserved + 4 samplerate(16.16)
            channels = U16(d, s + 16);
            sampleRate = (int)(U32(d, s + 24) >> 16);

            int child = s + 28;
            while (NextBox(d, ref child, entryEnd, out string sub, out _, out int cs, out int ce, out _))
            {
                if (sub == "esds" && ce <= entryEnd)
                {
                    ParseEsds(d, cs + 4, ce, ref codecObject, ref bitRate,
                        ref ascObject, ref ascFreq, ref ascChannels);
                }
                else if (sub == "btrt" && ce - cs >= 12 && bitRate <= 0)
                {
                    bitRate = (int)U32(d, ce - 4);   // bufferSizeDB + maxBitrate + avgBitrate
                }
            }
        }

        if (channels <= 0)
        {
            channels = ascChannels;
        }

        if (sampleRate <= 0)
        {
            sampleRate = AscFrequency(ascFreq);
        }

        string codec = CodecName(kind, codecObject, ascObject);
        return new AudioFormat(codec, sampleRate, channels, bitRate);
    }

    /// <summary>
    /// esds：ES_Descriptor(0x03) → DecoderConfigDescriptor(0x04，含 avgBitrate)
    /// → DecoderSpecificInfo(0x05，AAC 的 AudioSpecificConfig 两字节)。
    /// </summary>
    private static void ParseEsds(byte[] d, int from, int to,
        ref int codecObject, ref int bitRate, ref int ascObject, ref int ascFreq, ref int ascChannels)
    {
        int pos = from;
        while (NextDescriptor(d, ref pos, to, out byte tag, out int ds, out int de))
        {
            if (tag != 0x03 || de - ds < 3)
            {
                continue;
            }

            byte flags = d[ds + 2];
            int inner = ds + 3;
            if ((flags & 0x80) != 0)
            {
                inner += 2;                       // dependsOn_ES_ID
            }

            if ((flags & 0x40) != 0 && inner < de)
            {
                inner += 1 + d[inner];             // URLstring
            }

            if ((flags & 0x20) != 0)
            {
                inner += 2;                       // OCRstream
            }

            while (inner < de && NextDescriptor(d, ref inner, de, out byte sub, out int ss, out int se))
            {
                if (sub != 0x04 || se - ss < 13)
                {
                    continue;
                }

                if (codecObject == 0)
                {
                    codecObject = d[ss];
                }

                if (bitRate <= 0)
                {
                    bitRate = (int)U32(d, ss + 9);  // avgBitrate（bps）
                }

                int child = ss + 13;
                while (child < se && NextDescriptor(d, ref child, se, out byte leaf, out int ls, out int le))
                {
                    if (leaf == 0x05 && le - ls >= 2)
                    {
                        ascObject = d[ls] >> 3;
                        ascFreq = ((d[ls] & 0x07) << 1) | (d[ls + 1] >> 7);
                        ascChannels = (d[ls + 1] >> 3) & 0x0F;
                    }
                }
            }
        }
    }

    private static string CodecName(string fourcc, int objectType, int aot) => objectType switch
    {
        0x40 or 0x66 or 0x67 or 0x68 => aot switch
        {
            2 => "AAC-LC",
            5 => "HE-AAC",
            29 => "HE-AAC v2",
            _ => "AAC",
        },
        0x69 or 0x6B => "MP3",
        _ => fourcc.Length > 0 ? fourcc.ToUpperInvariant() : "AAC",
    };

    // AAC AudioSpecificConfig 的 samplingFrequencyIndex 表（0..12）。
    private static readonly int[] AscRates =
        [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    private static int AscFrequency(int index) =>
        index >= 0 && index < AscRates.Length ? AscRates[index] : 0;

    // ===== mp4：视频 sample entry（avc1 / hvc1 / av01 …） =====

    /// <summary>stsd → 第一枚视频 sample entry：压缩方式（fourcc）+ 画面尺寸 + profile/level。</summary>
    private static VideoFormat? ParseVideoStsd(byte[] d, int from, int to)
    {
        if (to - from < 16)
        {
            return null;
        }

        int entry = from + 8;
        long entrySize = U32(d, entry);
        if (entrySize < 86 || entry + entrySize > to)
        {
            return null;
        }

        int entryEnd = entry + (int)entrySize;
        string kind = TypeAt(d, entry + 4);
        string codec = VideoCodecName(kind);
        if (codec.Length == 0)
        {
            return null;
        }

        // VisualSampleEntry：6 reserved + 2 data_ref + 2 pre_defined + 2 reserved + 12 pre_defined
        // + 2 width + 2 height + 4 horizresolution + 4 vertresolution + 4 reserved + 2 frame_count
        // + 32 compressorname + 2 depth + 2 pre_defined = sample entry 头之后 78 字节
        int s = entry + 8;
        if (entryEnd - s < 78)
        {
            return null;
        }

        int width = U16(d, s + 24);
        int height = U16(d, s + 26);
        string profile = string.Empty;
        string level = string.Empty;

        int child = s + 78;
        while (NextBox(d, ref child, entryEnd, out string sub, out _, out int cs, out int ce, out _))
        {
            if (ce > entryEnd)
            {
                break;
            }

            if (sub == "avcC" && ce - cs >= 4)
            {
                profile = AvcProfileName(d[cs + 1]);
                level = AvcLevelName(d[cs + 3]);
            }
            else if (sub == "hvcC" && ce - cs >= 13)
            {
                profile = HevcProfileName((byte)(d[cs + 1] & 0x1F));
                level = HevcLevelName(d[cs + 12]);
            }
            else if (sub == "av1C" && ce - cs >= 2)
            {
                profile = Av1ProfileName((byte)(d[cs + 1] >> 5));
                level = Av1LevelName((byte)(d[cs + 1] & 0x1F));
            }
        }

        return new VideoFormat(codec, profile, level, width, height);
    }

    /// <summary>视频 sample entry 的 fourcc → 常见压缩方式名；认不出给空串（整行不摆）。</summary>
    private static string VideoCodecName(string fourcc) => fourcc switch
    {
        "avc1" or "avc2" or "avc3" or "avc4" => "H.264",
        "hvc1" or "hev1" => "H.265",
        "av01" => "AV1",
        "vp09" => "VP9",
        "mp4v" => "MPEG-4 Visual",
        "dvh1" or "dvhe" => "Dolby Vision",
        _ => string.Empty,
    };

    private static string AvcProfileName(byte profile) => profile switch
    {
        66 => "Baseline",
        77 => "Main",
        88 => "Extended",
        100 => "High",
        110 => "High 10",
        122 => "High 4:2:2",
        244 => "High 4:4:4",
        _ => string.Empty,
    };

    /// <summary>AVC level_idc（10 → 1.0、31 → 3.1、40 → 4.0、51 → 5.1）。</summary>
    private static string AvcLevelName(byte level) =>
        level == 0 ? string.Empty : "L" + (level / 10) + "." + (level % 10);

    private static string HevcProfileName(byte profile) => profile switch
    {
        1 => "Main",
        2 => "Main 10",
        3 => "Main Still Picture",
        4 => "Range Extensions",
        5 => "High Throughput",
        _ => string.Empty,
    };

    /// <summary>HEVC general_level_idc（120 → 4.0、123 → 4.1、153 → 5.1）。</summary>
    private static string HevcLevelName(byte level)
    {
        if (level == 0)
        {
            return string.Empty;
        }

        int major = level / 30;
        int minor = level % 30 / 3;
        return "L" + major + "." + minor;
    }

    private static string Av1ProfileName(byte profile) => profile switch
    {
        0 => "Main",
        1 => "High",
        2 => "Professional",
        _ => string.Empty,
    };

    /// <summary>AV1 seq_level_idx_0：每 4 个序号升一个大版本（8 → 4.0、13 → 5.1）。</summary>
    private static string Av1LevelName(byte index)
    {
        int major = 2 + index / 4;
        int minor = index % 4;
        return "L" + major + "." + minor;
    }

    // ===== mp3：第一帧帧头（+ Xing/Info 的 VBR 平均码率） =====

    private static readonly int[] Mpeg1L3Rates =
        [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];

    private static readonly int[] Mpeg2L3Rates =
        [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];

    private static AudioFormat? ParseMp3(byte[] d, long total)
    {
        int start = 0;
        if (d.Length >= 10 && TypeAt(d, 0) == "ID3")
        {
            int tagSize = ((d[6] & 0x7F) << 21) | ((d[7] & 0x7F) << 14)
                | ((d[8] & 0x7F) << 7) | (d[9] & 0x7F);
            start = 10 + tagSize;
            if ((d[5] & 0x10) != 0)
            {
                start += 10;   // footer
            }
        }

        for (int p = start; p + 4 <= d.Length; p++)
        {
            if (d[p] != 0xFF || (d[p + 1] & 0xE0) != 0xE0)
            {
                continue;
            }

            int version = (d[p + 1] >> 3) & 3;        // 3=MPEG1, 2=MPEG2, 0=MPEG2.5
            int layer = (d[p + 1] >> 1) & 3;          // 1=Layer III
            if (version == 1 || layer != 1)
            {
                continue;
            }

            int rateIndex = (d[p + 2] >> 4) & 0x0F;
            int freqIndex = (d[p + 2] >> 2) & 3;
            if (rateIndex is 0 or 15 || freqIndex == 3)
            {
                continue;
            }

            int[] modes = version == 3 ? [44100, 48000, 32000] : version == 2
                ? [22050, 24000, 16000] : [11025, 12000, 8000];
            int sampleRate = modes[freqIndex];
            int kbps = (version == 3 ? Mpeg1L3Rates : Mpeg2L3Rates)[rateIndex];
            int channels = ((d[p + 3] >> 6) & 3) == 3 ? 1 : 2;

            // Xing/Info：有帧数就用整首的字节数换平均码率，VBR 不报第一帧那个 CBR 值
            int xing = p + 4 + (version == 3
                ? (channels == 1 ? 21 : 36)
                : (channels == 1 ? 13 : 21));
            if (total > 0 && xing + 12 <= d.Length
                && (Encoding.ASCII.GetString(d, xing, 4) is "Xing" or "Info")
                && (U32(d, xing + 4) & 1) != 0)
            {
                long frames = U32(d, xing + 8);
                int samples = version == 3 ? 1152 : 576;
                if (frames > 0)
                {
                    double seconds = frames * (double)samples / sampleRate;
                    if (seconds > 0)
                    {
                        kbps = (int)Math.Round(total * 8 / seconds / 1000.0);
                    }
                }
            }

            return new AudioFormat("MP3", sampleRate, channels, kbps * 1000);
        }

        return null;
    }

    // ===== box / descriptor 的通用读法 =====

    /// <summary>顺序读一枚 ISO BMFF box；boxEnd 可能超出 to（头被截断），调用方据此决定要不要补读。</summary>
    private static bool NextBox(byte[] d, ref int pos, int to,
        out string type, out int boxStart, out int payloadStart, out int boxEnd, out long declared)
    {
        type = string.Empty;
        boxStart = payloadStart = boxEnd = pos;
        declared = 0;
        if (pos + 8 > to || pos + 8 > d.Length)
        {
            return false;
        }

        long size = U32(d, pos);
        int header = 8;
        if (size == 1)
        {
            if (pos + 16 > d.Length)
            {
                return false;
            }

            size = ((long)U32(d, pos + 8) << 32) | U32(d, pos + 12);
            header = 16;
        }
        else if (size == 0)
        {
            size = to - pos;
        }

        if (size < header || pos + size > int.MaxValue)
        {
            return false;
        }

        declared = size;
        type = TypeAt(d, pos + 4);
        boxStart = pos;
        payloadStart = pos + header;
        boxEnd = pos + (int)size;
        pos = boxEnd;
        return true;
    }

    private static bool FindBox(byte[] d, int from, int to, string want,
        out int boxStart, out int payloadStart, out int boxEnd, out long declared)
    {
        int pos = from;
        while (NextBox(d, ref pos, to, out string type, out int bs, out int ps, out int be, out long size))
        {
            if (type == want)
            {
                boxStart = bs;
                payloadStart = ps;
                boxEnd = be;
                declared = size;
                return true;
            }

            if (pos > to)
            {
                break;
            }
        }

        boxStart = payloadStart = boxEnd = 0;
        declared = 0;
        return false;
    }

    /// <summary>MPEG-4 descriptor：tag + 7-bit 变长 size + payload。</summary>
    private static bool NextDescriptor(byte[] d, ref int pos, int to, out byte tag, out int start, out int end)
    {
        tag = 0;
        start = end = pos;
        if (pos >= to || pos >= d.Length)
        {
            return false;
        }

        tag = d[pos++];
        int size = 0;
        for (int i = 0; i < 4 && pos < to && pos < d.Length; i++)
        {
            byte v = d[pos++];
            size = (size << 7) | (v & 0x7F);
            if ((v & 0x80) == 0)
            {
                break;
            }
        }

        start = pos;
        end = (int)Math.Min((long)pos + size, to);
        pos = end;
        return start < end;
    }

    private static string TypeAt(byte[] d, int p) =>
        p >= 0 && p + 4 <= d.Length ? Encoding.ASCII.GetString(d, p, 4) : string.Empty;

    private static uint U32(byte[] d, int p) =>
        p >= 0 && p + 4 <= d.Length
            ? ((uint)d[p] << 24) | ((uint)d[p + 1] << 16) | ((uint)d[p + 2] << 8) | d[p + 3]
            : 0;

    private static int U16(byte[] d, int p) =>
        p >= 0 && p + 2 <= d.Length ? (d[p] << 8) | d[p + 1] : 0;
}
