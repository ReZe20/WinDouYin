using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using SkiaSharp;
using SkiaSharp.Views.Windows;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using WinDouYin.Memory;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinDouYin.Contracts;
using WinDouYin.Service;
using WinRT.Interop;

namespace WinDouYin.Controls;

public sealed partial class MfStageControl
{
    /// <summary>
    /// 候场被内存压力挡下时的折中：不开解码管线，只把首块（连同 moov 头）取进缓存。
    /// 实测上台时 PrimeAsync 走缓存命中只要 32~62ms，冷网络则要 1.5~2.3 秒——那 1.5~2.3 秒就是
    /// 关掉预载后「切换视频阻塞」的全部差价。代价只有几 MB 块缓存，不是 90~200MB 的第二条管线。
    /// </summary>
    private void StartLiteWarm(string url)
    {
        // 图文/文章不是网络视频，没有首块可预热
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // 这个地址的首块刚取过（回看、连着来回切）：不再惊动网络
        if (MediaCache.Has(url, 0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            long began = Environment.TickCount64;
            try
            {
                using HttpRangeStream stream = new(url);
                await stream.PrimeAsync().ConfigureAwait(false);
                MfLog.Write($"net: 候场轻预热 {Environment.TickCount64 - began}ms · {UrlStub(url)}");
            }
            catch (Exception ex)
            {
                // 轻预热纯属优化：失败不影响上台后自己重装，也不该把页面推进错误态
                MfLog.Write($"net: 候场轻预热没成（不影响上台装载）{ex.GetType().Name} · {UrlStub(url)}");
            }
        });
    }
}
