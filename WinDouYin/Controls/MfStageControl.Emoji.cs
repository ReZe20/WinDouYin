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
    /// <summary>插进正文的表情图边长（DIP）与它高出基线多少（见 InsertImage 的 ascent）。</summary>
    private const int EmojiSize = 18;
    private const int EmojiAscent = 14;

    /// <summary>
    /// 表情"标签字符"的基码位：图片后面紧跟一个 1px 全透明的私用区字符，值 = 0xE000 + 表情序号。
    /// 图片本身不记来源（RichEditBox 也没给"读回图片"的口子），取发送文本时靠这个标签把码还回来。
    /// </summary>
    private const char EmojiTagBase = '\uE000';

    /// <summary>弹幕表情格子建过没（一次运行建一次：214 个 Image 不必每次开面板重来）。</summary>
    private bool _emojiBuilt;

    /// <summary>发送弹幕在飞（手快点两下别发两条）。</summary>
    private bool _danmakuSending;

    /// <summary>取表情表那一发（在飞的共用同一个任务，别各点各的）。</summary>
    private Task<IReadOnlyList<EmojiItem>>? _emojiTask;

    /// <summary>
    /// 表情面板打开：第一次去要官方表情表（371 条里 hide=0 的 214 条），摆成每行 8 个的格子。
    /// 图直接 BitmapImage 取（实测那些签名链不用带任何头，200 + webp，CDN 缓存一年）。
    /// </summary>
    private async void OnEmojiFlyoutOpened(object? sender, object e)
    {
        // 这枚弹层的 Opened 已被本处理器占住，主题补色就写在最前面——早退那一拍不能让它带着旧配色出场
        App.ApplyFlyoutTheme(sender!, e);

        if (_emojiBuilt)
        {
            return;
        }

        IReadOnlyList<EmojiItem> list = await EnsureEmojiAsync();
        if (_tornDown || list.Count == 0)
        {
            MfLog.Write("app: 表情面板开不起来（表情表是空的）");
            return;   // 没拿到：下次开面板再试（_emojiBuilt 仍是 false）
        }

        _emojiBuilt = true;
        ShowEmojiTiles(list);
        MfLog.Write($"app: 表情面板 {list.Count} 个");
    }

    /// <summary>
    /// 表情表：一次运行取一次（在飞的共用同一个任务）。表放在 <see cref="EmojiCatalog"/> 里，
    /// 两个舞台实例与评论正文共用；别的实例已经取到就直接用，不再发第二发。
    /// </summary>
    private Task<IReadOnlyList<EmojiItem>> EnsureEmojiAsync()
    {
        if (EmojiCatalog.Count > 0)
        {
            return Task.FromResult(EmojiCatalog.List);
        }

        return _emojiTask ??= LoadEmojiAsync();
    }

    private async Task<IReadOnlyList<EmojiItem>> LoadEmojiAsync()
    {
        try
        {
            // 表情表跟评论同一发签名链；拉取也放线程池，回到 UI 再装表（EmojiCatalog 只许 UI 线程写）。
            IReadOnlyList<EmojiItem> list = await Task.Run(
                () => Douyin.Feed.EmojiListAsync(CancellationToken.None));
            EmojiCatalog.Set(list);   // 评论正文按这张表把 [码] 换成图
            return EmojiCatalog.List;
        }
        catch (Exception ex)
        {
            _emojiTask = null;   // 放开：下次再试
            MfLog.Write("app: 表情表取不到：" + ex.GetType().Name + " · " + ex.Message);
            return EmojiCatalog.List;
        }
    }

    private void ShowEmojiTiles(IReadOnlyList<EmojiItem> list)
    {
        var tiles = new List<EmojiTile>(list.Count);
        foreach (EmojiItem emoji in list)
        {
            tiles.Add(new EmojiTile(emoji));
        }

        EmojiRepeater.ItemsSource = tiles;
    }

    private void OnDanmakuEmojiTileClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: EmojiItem emoji })
        {
            _ = InsertEmojiAsync(emoji, DanmakuInput);
        }
    }

    /// <summary>
    /// 往输入框里插一个官方表情（**真图片**，不是码）：图用 RichEditBox 的 InsertImage 插到光标处，
    /// 紧跟一个 1px 透明的标签字符带走"这是第几个表情"。图得先转成 PNG——抖音图床只给 webp，
    /// 而 InsertImage 只认 PNG/JPEG（见 EmojiImage）。
    /// </summary>
    private async Task InsertEmojiAsync(EmojiItem emoji, RichEditBox target)
    {
        int index = EmojiCatalog.IndexOf(emoji);
        if (index < 0 || index > char.MaxValue - EmojiTagBase)
        {
            return;
        }

        byte[]? png = await EmojiImage.LoadPngAsync(emoji.ImageUrl);
        if (_tornDown)
        {
            return;
        }

        if (png is null)
        {
            Toast("获取表情失败");
            return;
        }

        try
        {
            // 图与标签分两下落地，中间那一次 TextChanged 读到的是"有图无标签"的半成品；
            // 评论框那道外来图扫描会把它当外来图抹掉＝点了表情框里没东西。整拍抬着，落完再放（finally）。
            _emojiInserting = true;

            ITextSelection selection = target.Document.Selection;
            // 光标处原本的字号/颜色，插完标签要照原样还回去。
            // 不能拿 Document.GetDefaultCharacterFormat() 当「原本」：那份文档默认不跟着 XAML 的 FontSize 走
            // （RichEditBox 里它回 0），照它还回去＝后面打的字全塌成 1 个点高。
            float typingSize = selection.CharacterFormat.Size;
            var typingColor = selection.CharacterFormat.ForegroundColor;
            int caretBefore = selection.StartPosition;   // 图落在这一位，占一枚 U+FFFC
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(png.AsBuffer());
            stream.Seek(0);
            selection.InsertImage(EmojiSize, EmojiSize, EmojiAscent, VerticalCharacterAlignment.Baseline, emoji.Code, stream);

            // 标签字符：1px、全透明，用户看不见；取发送文本时它把码还回来。
            // 实测（10-28 探针）InsertImage 之后插入点留在图片**之前**——不先挪到图右边，标签会跑到图左边，
            // 光标也停在表情前面（看着像一根多余的小杠），删掉图之后标签没人认领。
            int imageEnd = caretBefore + 1;
            selection.SetRange(imageEnd, imageEnd);
            selection.SetText(TextSetOptions.None, ((char)(EmojiTagBase + index)).ToString());

            // SetText 之后范围收起在标签后面，直接上格式只会改"待输入格式"——先把那一枚圈出来再上
            selection.SetRange(imageEnd, imageEnd + 1);
            selection.CharacterFormat.Size = 1;
            selection.CharacterFormat.ForegroundColor = Microsoft.UI.Colors.Transparent;
            selection.SetRange(imageEnd + 1, imageEnd + 1);   // 光标停在标签右边：接着打字打在表情后面

            // 光标停在标签后面：把插入点的字号/颜色还回插表情之前那一份，别让后面打的字也变成 1px 透明
            if (typingSize <= 0f)
            {
                typingSize = (float)target.FontSize * 72f / 96f;   // Size 单位是「点」，XAML FontSize 是 px
            }

            if (typingColor.A == 0 && target.Foreground is SolidColorBrush typingBrush)
            {
                // 空框里光标处读回来的前景是全透明（跟 Size 回 0 一族），照它还回去＝后面打的字看不见
                typingColor = typingBrush.Color;
            }

            selection.CharacterFormat.Size = typingSize;
            selection.CharacterFormat.ForegroundColor = typingColor;

            target.Focus(FocusState.Programmatic);
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 插表情失败：" + ex.GetType().Name + " · " + ex.Message);
            Toast("这个表情插不进去");
        }
        finally
        {
            _emojiInserting = false;
        }
    }

    /// <summary>
    /// 取 RichEditBox 的正文（发送要用）：标签字符换回表情码，图片占位符与段落符丢掉。
    /// 弹幕和评论两条输入都走这里——它们的图一个字符都不占（只有一个对象符 + 一个标签）。
    /// </summary>
    private static string EmojiBoxText(RichEditBox box)
    {
        box.Document.GetText(TextGetOptions.None, out string raw);
        return EmojiBoxText(raw);
    }

    private static string EmojiBoxText(string raw)
    {
        var text = new StringBuilder();
        foreach (char c in raw)
        {
            int index = c - EmojiTagBase;
            string code = EmojiCatalog.CodeAt(index);
            if (code.Length > 0)
            {
                text.Append(code);
                continue;
            }

            if (c is '\r' or '\n' or '\uFFFC')
            {
                continue;   // 段落符 / 图片占位符：跳过（码由标签带上）
            }

            text.Append(c);
        }

        return text.ToString();
    }

    private string DanmakuText() => EmojiBoxText(DanmakuInput);

    private string CommentBoxText() => EmojiBoxText(CommentInput);
}
