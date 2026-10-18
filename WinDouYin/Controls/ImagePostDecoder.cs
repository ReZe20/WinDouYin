using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Net.Http;
using System.Threading.Tasks;

namespace WinDouYin.Controls;

/// <summary>
/// 图文帖解码：图都是 WebP（RIFF/WEBP），XAML 的 BitmapImage 对裸 WebP 加载不稳（常见空白），
/// 走 SkiaSharp 解码成像素，经 SoftwareBitmap(Bgra8) 塞进 SoftwareBitmapSource（WinUI 原生可显示）。
/// </summary>
/// <summary>解出来的一张图 + 它在原 entries 里的下标（实况地址要与图下标对齐）。</summary>
internal sealed record DecodedImage(int Index, SoftwareBitmapSource Source);

internal static class ImagePostDecoder
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>逐张解码；一张失败就跳过，别拖整组。下标带出去，别让后面的实况错位。</summary>
    public static async Task<IReadOnlyList<DecodedImage>> DecodeAsync(IReadOnlyList<string> urls)
    {
        var result = new List<DecodedImage>(urls.Count);
        for (int i = 0; i < urls.Count; i++)
        {
            try
            {
                using HttpRequestMessage req = new(HttpMethod.Get, urls[i]);
                req.Headers.TryAddWithoutValidation("Referer", "https://www.douyin.com/");
                using HttpResponseMessage resp = await Http.SendAsync(req);
                if (!resp.IsSuccessStatusCode)
                {
                    continue;
                }

                byte[] bytes = await resp.Content.ReadAsByteArrayAsync();
                using SKBitmap bmp = SKBitmap.Decode(bytes);
                if (bmp is null)
                {
                    continue;
                }

                result.Add(new DecodedImage(i, await ToSourceAsync(bmp)));
            }
            catch
            {
                // 一张炸掉不拖整组
            }
        }

        return result;
    }

    /// <summary>SKBitmap → SoftwareBitmapSource：BGRA8 + premultiplied，像素一次直拷。</summary>
    private static async Task<SoftwareBitmapSource> ToSourceAsync(SKBitmap bmp)
    {
        // WinUI 的 SoftwareBitmapSource 只吃 BGRA8/Premultiplied。Skia 解出来不一定是，
        // 统一回画到一张 Bgra8888+Premul 画布上，再 CreateCopyFromBuffer。
        using SKBitmap premul = new(
            new SKImageInfo(bmp.Info.Width, bmp.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(premul))
        {
            canvas.DrawBitmap(bmp, 0, 0);
        }

        var software = Windows.Graphics.Imaging.SoftwareBitmap.CreateCopyFromBuffer(
            premul.Bytes.AsBuffer(),
            Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            premul.Info.Width,
            premul.Info.Height,
            Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);

        SoftwareBitmapSource src = new();
        await src.SetBitmapAsync(software);
        return src;
    }
}
