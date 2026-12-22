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
    /// 发送弹幕：正文走 <see cref="DanmakuText"/>（表情图换回码），位置取当前播放时间（毫秒，接口按这个定位），
    /// 接口 <c>danmaku/post_v2/</c>（见 <see cref="NativeFeed.DanmakuPostAsync"/>）。
    /// 成了就清空输入框，并把自己这条推上屏（自己的弹幕服务端要等下次翻页窗口才带回来，先自己贴一条）；
    /// 没成弹服务端原话——**输入框里的字留着**，别让人白打一遍。
    /// </summary>
    private async void OnDanmakuSend(object sender, RoutedEventArgs e)
    {
        string text = DanmakuText().Trim();
        if (text.Length == 0)
        {
            return;
        }

        if (NoAccount)
        {
            Toast("登录之后才能发弹幕");
            return;
        }

        if (_danmakuSending)
        {
            return;   // 手快点两下别发两条
        }

        double position = _player.PlaybackSession.Position.TotalSeconds;
        _danmakuSending = true;
        try
        {
            (bool ok, string id, string note) = await Douyin.Feed.DanmakuPostAsync(
                ItemId ?? string.Empty, text, (long)(position * 1000), CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            if (!ok)
            {
                MfLog.Write("app: 发弹幕没成 " + note);
                Toast("弹幕发送失败");
                return;
            }

            DanmakuInput.Document.SetText(TextSetOptions.None, string.Empty);
            PushMineDanmaku(new DanmakuItem(position, text, Douyin.Feed.MyUid, id, 0, false));
            MfLog.Write($"app: 弹幕发出去了 id={id} · uid已记={Douyin.Feed.MyUid.Length > 0}");
            Toast("弹幕成功发送");
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 发弹幕报错 " + ex.GetType().Name + " · " + ex.Message);
            Toast("弹幕发送失败");
        }
        finally
        {
            _danmakuSending = false;
        }
    }

    // 恢复默认：不透明 80%、显示区域两行、字体适中、速度适中
    private static string RowsStepText(int value) => value switch
    {
        0 => "单行",
        1 => "两行",
        _ => "三行",
    };

    private static string FontStepText(int value) => value switch
    {
        0 => "较小",
        1 => "适中",
        _ => "较大",
    };

    private static string SpeedStepText(int value) => value switch
    {
        0 => "较慢",
        1 => "适中",
        _ => "较快",
    };

    private void OnDanmakuReset(object sender, RoutedEventArgs e)
    {
        DanmakuOpacitySlider.Value = 80;
        DanmakuAreaSlider.Value = 1;
        DanmakuFontSlider.Value = 1;
        DanmakuSpeedSlider.Value = 1;
    }

    private void OnDanmakuOpacityChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (DanmakuOpacityText is null)
        {
            return;
        }

        DanmakuOpacityText.Text = ((int)e.NewValue) + "%";
        _danmakuOpacity = e.NewValue / 100.0;
        ApplyDanmakuSettings();
        PersistDanmakuSettings();
    }

    private void OnDanmakuAreaChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (DanmakuAreaText is null)
        {
            return;
        }

        DanmakuAreaText.Text = RowsStepText((int)e.NewValue);
        _danmakuRows = (int)e.NewValue;
        ApplyDanmakuSettings();
        PersistDanmakuSettings();
    }

    private void OnDanmakuFontChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (DanmakuFontText is null)
        {
            return;
        }

        DanmakuFontText.Text = FontStepText((int)e.NewValue);
        _danmakuFont = (int)e.NewValue;
        ApplyDanmakuSettings();
        PersistDanmakuSettings();
    }

    private void OnDanmakuSpeedChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (DanmakuSpeedText is null)
        {
            return;
        }

        DanmakuSpeedText.Text = SpeedStepText((int)e.NewValue);
        _danmakuSpeed = (int)e.NewValue;
        ApplyDanmakuSettings();

        // 速度是唯一"新字才生效就不算数"的一项：场上这批当场换过去（见 ApplyDanmakuSpeed），
        // 否则改完得等它们在旧速度上飞完，看上去就是这个滑块不管用
        ApplyDanmakuSpeed();
        PersistDanmakuSettings();
    }

    /// <summary>
    /// 把四项设置从共享设置摆到滑块上（装载时走一次）。摆的过程会触发各自的 ValueChanged，
    /// 那条路会把字段、标签、层都对齐好——所以这里不用再手动 ApplyDanmakuSettings。
    /// </summary>
    private void LoadDanmakuSettings()
    {
        ViewModels.AppSettingsViewModel s = AppSettings();
        try
        {
            DanmakuOpacitySlider.Value = Math.Clamp(s.DanmakuOpacity, 0, 100);
            DanmakuAreaSlider.Value = Math.Clamp(s.DanmakuRows, 0, 2);
            DanmakuFontSlider.Value = Math.Clamp(s.DanmakuFont, 0, 2);
            DanmakuSpeedSlider.Value = Math.Clamp(s.DanmakuSpeed, 0, 2);
        }
        finally
        {
            _danmakuSettingsLoading = false;
        }
    }

    /// <summary>
    /// 四项设置写回共享设置（防抖落盘由 SettingsViewModel 兜）。
    /// 装载那一趟不写：那一路的值本来就是从设置读进来的，写回去等于拿 XAML 初值冲掉人家记住的
    /// （音量那一轮就是这么冲的——见 OnVolumeSliderChanged 上的注释）。
    /// </summary>
    private void PersistDanmakuSettings()
    {
        if (_danmakuSettingsLoading)
        {
            return;
        }

        ViewModels.AppSettingsViewModel s = AppSettings();
        s.DanmakuOpacity = (int)Math.Round(_danmakuOpacity * 100);
        s.DanmakuRows = _danmakuRows;
        s.DanmakuFont = _danmakuFont;
        s.DanmakuSpeed = _danmakuSpeed;
    }

    /// <summary>
    /// 弹幕列表：把取到的摊开看（行样全在 XAML 那条 DanmakuListFlyout 里，数据铺进 DanmakuListRows）。
    /// 位置钉在"弹幕设置"那颗按钮正上方（同一个锚点）；设置那个浮出层先收起来再开这个（两个 flyout 会互踩），
    /// 并且挪到下一拍再 Show——Hide 与 Show 挤在同一拍里，新的那个会被 light-dismiss 连带收掉。
    /// </summary>
    private void OnDanmakuList(object sender, RoutedEventArgs e)
    {
        DanmakuListRows.Clear();
        foreach (DanmakuItem item in _danmakuItems)
        {
            DanmakuListRows.Add(new ViewModels.DanmakuRowViewModel(
                item,
                FormatTime(item.Seconds),
                item.Liked || _likedDanmakuIds.Contains(DanmakuKey(item))));
        }

        DanmakuSettingsFlyout.Hide();
        _ui.TryEnqueue(() => FlyoutBase.ShowAttachedFlyout(DanmakuSettingsButton));
    }

    /// <summary>空列表那行字：条数一变函数绑定自己重来（见 DanmakuListFlyout 里那两处 x:Bind）。</summary>
    private string DanmakuListHint(int count) =>
        _danmakuFor.Length == 0 ? "这条还没取弹幕" : "这条还没弹幕（或者还在取的路上）";

    /// <summary>同上：空不空的换算（参数是条数——它的作用就是给绑定一条能跟着变的路径）。</summary>
    private Visibility DanmakuListHintVisible(int count) =>
        count == 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 列表里那颗心的点赞：跟场上按钮同一个核（写接口 danmaku/digg + <see cref="_likedDanmakuIds"/> 一本账）。
    /// 界面全交给绑定：行 VM 的 Liked 一变，字形（EB51↔EB52）与颜色自己跟着转（转换器在 Converters/ 下）。
    /// 服务端说成了才改，不假装赞上了。
    /// </summary>
    private async void OnDanmakuRowLike(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not ViewModels.DanmakuRowViewModel row)
        {
            return;
        }

        if (NoAccount)
        {
            Toast("登录之后才能操作弹幕");
            return;
        }

        string danmakuId = row.Item.DanmakuId;
        string awemeId = ItemId ?? string.Empty;
        if (danmakuId.Length == 0 || awemeId.Length == 0)
        {
            Toast("拿不到这条的身份（弹幕 id / 视频 id），赞不了");
            return;
        }

        string key = DanmakuKey(row.Item);
        bool wasLiked = row.Liked;
        button.IsEnabled = false;
        try
        {
            (bool ok, string note) = await Douyin.Feed.DanmakuDiggAsync(awemeId, danmakuId, !wasLiked, CancellationToken.None);
            if (_tornDown)
            {
                return;
            }

            if (!ok)
            {
                Toast(note);
                return;
            }

            if (wasLiked)
            {
                _likedDanmakuIds.Remove(key);
            }
            else
            {
                _likedDanmakuIds.Add(key);
            }

            row.Liked = !wasLiked;
            Toast(note);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    // ===== 弹幕层 =====

    /// <summary>弹幕进层的门：PumpDanmaku 按播放进度往这儿送（手工插一条也走它：uid/id/赞数都空）。</summary>
    public void PushDanmaku(string text) =>
        PushDanmaku(new DanmakuItem(_player.PlaybackSession.Position.TotalSeconds, text, string.Empty, string.Empty, 0, false));

    /// <summary>
    /// 自己刚发出去的那条进层：先塞进**时间轴**（拖回到这个点再播会照常出现），再立刻上屏一次——
    /// 上屏碰不上空道就挂在等待队列里由每拍来捞（自己发的必须看得见，不按"没道就丢"办）。
    /// </summary>
    private void PushMineDanmaku(DanmakuItem item)
    {
        if (_tornDown)
        {
            return;
        }

        if (item.DanmakuId.Length > 0)
        {
            _danmakuMineIds.Add(item.DanmakuId);   // 在册：uid 判据失手（没查成登录态/应答形状变了）时靠它认"我发的"
        }

        int at = _danmakuItems.FindIndex(x => x.Seconds > item.Seconds);
        if (at < 0)
        {
            at = _danmakuItems.Count;
        }

        _danmakuItems.Insert(at, item);
        if (at <= _danmakuCursorIndex)
        {
            _danmakuCursorIndex++;   // 插在游标前：已经手动上过屏，别让游标再吐一遍
        }
        else
        {
            _danmakuPostedIds.Add(item.DanmakuId);   // 落在游标后面（罕见）：吐到它那一拍跳过
        }

        PushDanmaku(item);
    }

    /// <summary>
    /// 一条弹幕上屏：文字放进层里，运动交给**合成器动画**——一个 Storyboard 改它自己的
    /// TranslateTransform.X，跑在合成线程上，UI 线程再忙也不掉帧（原来 33ms 手搓位移那套又抖又跟不住视频）。
    /// 起点在右边界外、终点完全滑出左边界，时长 = 距离 ÷ 速度；SpeedRatio 跟着倍速。
    /// 位置由视频时间决定 ⇒ 暂停、拖拽、倍速三种情况都能精确对回去（见 SeekDanmaku / SyncDanmakuMotion）。
    /// </summary>
    private void PushDanmaku(DanmakuItem item) => PushDanmakuCore(item, allowQueue: true);

    /// <summary>
    /// 上屏的实体。别人发的：没空道就丢（比叠成一团强）。自己发的：<paramref name="allowQueue"/> 为真时先挂进
    /// _danmakuMineWaiting 等下一拍；等够 6 秒还挤就挑最闲的道硬上——自己刚发的必须看得见。
    /// </summary>
    private void PushDanmakuCore(DanmakuItem item, bool allowQueue)
    {
        string text = item.Text;
        if (_tornDown || !_danmakuOn || _standby || text.Length == 0 || DanmakuLayer.ActualWidth <= 1)
        {
            return;
        }

        double speed = DanmakuSpeed();
        double position = _player.PlaybackSession.Position.TotalSeconds;

        // 入场位置**按视频时间算**：这条"现在就该在"哪儿，就从哪儿起步。
        // 老写法一律从右边界外开始，可推送是 250ms 一拍——晚一拍就落后视频钟约 35px，
        // 一按住把它掰回"视频时间该在的位置"就是用户看到的那下抽动。
        // 这样动画位置 == 命中用的位置 == 按住钉住的位置，一个数，怎么摆都不跳。
        double from = DanmakuLayer.ActualWidth - ((position - item.Seconds) * speed);
        if (from + 1 >= DanmakuLayer.ActualWidth)
        {
            from = DanmakuLayer.ActualWidth;   // 还没到点（余量很小）：从右边界外进
        }

        bool mine = IsMine(item);
        var label = new DanmakuText
        {
            Text = text,
            Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
            FontSize = DanmakuFontSize(),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Opacity = _danmakuOpacity,
        };

        // 背景板实际是浅色时（应用主题浅色，或自定义下背景板显式设浅色），白字压在亮底上几乎看不见：
        // 给别人的弹幕垫一层深色底。深色背景板保持原来的白字裸字观感，不加任何底。
        // 自己的弹幕：文字外再套一圈高亮框（抖音红描边 + 红轻底），活视频里一眼认出是自己刚发的。
        // 壳里的文字单独留一份引用：悬停变色、改字号都落在它身上（Border 没有 Foreground）。
        bool lightBackdrop = Settings.IsStageBackdropLight;
        FrameworkElement view = label;
        if (mine || lightBackdrop)
        {
            view = new Border
            {
                Child = label,
                BorderBrush = mine ? new SolidColorBrush(DanmakuAccent) : null,
                BorderThickness = mine ? new Thickness(2) : new Thickness(0),
                CornerRadius = new CornerRadius(mine ? 10 : 6),
                Background = new SolidColorBrush(mine
                    ? Windows.UI.Color.FromArgb(0x40, 0xFE, 0x2C, 0x55)
                    : Windows.UI.Color.FromArgb(0x99, 0x00, 0x00, 0x00)),
                Padding = mine ? new Thickness(8, 0, 8, 2) : new Thickness(6, 0, 6, 2),
            };
        }

        // 宽度先自己量：动画终点（完全滑出左边）与"挑哪条道"都要用它，等布局回填太晚。
        // 同台词+同字号+同壳形直接吃缓存（见 DanmakuText.WidthCache），量宽同步排版只跑新形状；
        // 表情表没到时不进缓存——那会儿量的是字面量宽，表一到全变（表落地时整表作废）。
        label.PrepareForMeasure();
        int widthKind = mine ? 2 : lightBackdrop ? 1 : 0;
        double fontSize = DanmakuFontSize();
        double width;
        if (EmojiCatalog.Count > 0
            && WinDouYin.Controls.DanmakuText.TryCachedWidth(text, fontSize, widthKind, out double cachedWidth))
        {
            width = cachedWidth;
        }
        else
        {
            view.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            width = view.DesiredSize.Width;
            if (EmojiCatalog.Count > 0)
            {
                WinDouYin.Controls.DanmakuText.CacheWidth(text, fontSize, widthKind, width);
            }
        }

        // 暂停里发出的字（只有自己发的那条会这么来）：视频时钟没在走，它"现在就该在"的地方就是右缘外——
        // 那样暂停时既看不见、也点不到。把锚点前挪"一条字宽 + 空当"，让它停在屏内（下面那拍会把它停住：
        // 视频停字就停），恢复播放从那儿接着飞。时间轴里那份仍按真实时间：拖回去再播照常从右缘进场。
        if (mine && _player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
        {
            item = item with { Seconds = position - ((width + DanmakuGap) / speed) };
            from = DanmakuLayer.ActualWidth - ((position - item.Seconds) * speed);
        }

        if (from + width <= 0)
        {
            return;   // 已经整条滑出去了（推送积压时会有）：不补放，跳过去
        }

        // 挑一条不会跟前一条叠上的道
        int lane = PickDanmakuLane(item.Seconds, width, speed);
        if (lane < 0 && mine)
        {
            if (allowQueue)
            {
                if (!_danmakuMineWaiting.Contains(item))
                {
                    _danmakuMineWaiting.Add(item);   // 自己发的：没道先不丢，下一拍再来（见 FlushMineDanmaku）
                }

                return;
            }

            lane = ForcedMineDanmakuLane();   // 等够久了还挤：挑最闲的道硬上（宁可短暂擦肩也不静默消失）
        }

        if (lane < 0)
        {
            return;   // 别人的：三条道都挤着就先不显示这条（比叠成一团强）
        }

        var slide = new TranslateTransform { X = from };
        view.RenderTransform = slide;
        Canvas.SetLeft(view, 0);
        Canvas.SetTop(view, DanmakuLaneTop(lane));

        var move = new DoubleAnimation
        {
            From = from,
            To = -width,
            Duration = TimeSpan.FromSeconds((from + width) / speed),
        };
        Storyboard.SetTarget(move, slide);
        Storyboard.SetTargetProperty(move, "X");

        var story = new Storyboard { SpeedRatio = DanmakuRate() };
        story.Children.Add(move);

        // 交互不挂在字上：层的留白不吃鼠标，命中统一在 Root 那层按"指针位置 + 视频时间"算
        // （见 DanmakuAt）——这样重叠时也只认真正被指着的那条。
        var run = new DanmakuRun(view, label, slide, story, move, item, lane, width, speed);
        story.Completed += (_, _) => RetireDanmaku(run);
        view.SizeChanged += (_, e) => ResizeDanmaku(run, e.NewSize.Width);

        DanmakuLayer.Children.Add(view);
        _danmakuRuns.Add(run);
        _danmakuMineWaiting.Remove(item);
        _danmakuLanes[lane].Last = run;
        _lastDanmakuLane = lane;   // 下一条从下一条道开始轮（显示区域那几行才都会被用到）
        story.Begin();

        // 视频没在播（暂停里刚发的字、缓冲中推到的一拍）：起表就叫停——弹幕跟视频时钟走，视频停字就停。
        // 位置就停在 from 上（它等于"视频时间该在的位置"，命中/钉住也是这个数）；恢复播放由
        // SyncDanmakuMotion 接着放，和拖拽那条路（RetargetDanmaku）同一套路数。
        if (_player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
        {
            story.Stop();
            slide.X = from;
            run.Frozen = true;
            run.FrozenAtSeconds = position;
        }

        if (!_danmakuPushed)
        {
            _danmakuPushed = true;
            MfLog.Write($"app: 弹幕首次上屏 · 层 {DanmakuLayer.ActualWidth:F0}x{DanmakuLayer.ActualHeight:F0} · 字宽 {width:F0} · 速率 {DanmakuRate():0.##}");
        }
    }

    /// <summary>表情表晚到、字号改变时更新宽度；动画终点和命中范围一起换，当前位置不动。</summary>
    private void ResizeDanmaku(DanmakuRun run, double width)
    {
        if (!_danmakuRuns.Contains(run) || width <= 0 || Math.Abs(width - run.Width) < 0.5)
        {
            return;
        }

        double x = DanmakuX(run);
        run.Width = width;
        run.Move.To = -width;
        if (!run.Frozen)
        {
            run.Story.Stop();
            run.Slide.X = x;
            ResumeFromCurrent(run);
        }
    }

    /// <summary>一条飞完了：从层里摘掉（合成器跑完自己回调，不用计时器轮询）。</summary>
    private void RetireDanmaku(DanmakuRun run)
    {
        if (ReferenceEquals(run, _hoverRun))
        {
            _hoverRun = null;
            _hoverX = 0;
        }

        _danmakuRuns.Remove(run);
        DanmakuLayer.Children.Remove(run.View);
    }

    /// <summary>清空弹幕层：在飞的动画一个个停掉（关开关和拆台都走它），道上的记账也归零。</summary>
    private void ClearDanmaku()
    {
        ClearDanmakuHover();

        foreach (DanmakuRun run in _danmakuRuns)
        {
            run.Story.Stop();
        }

        _danmakuRuns.Clear();
        DanmakuLayer.Children.Clear();
        _danmakuMineWaiting.Clear();   // 自己发的那几条还没上台的一并作废（关开关/换台都算"这一屏收摊"）

        foreach (DanmakuLane lane in _danmakuLanes)
        {
            lane.Last = null;
        }
    }

    /// <summary>当前播放速率（弹幕跟视频时间走：1.5 倍速时字也快 1.5 倍）。</summary>
    private double DanmakuRate()
    {
        double rate = _player.PlaybackSession.PlaybackRate;
        return double.IsFinite(rate) && rate > 0.1 ? rate : 1.0;
    }

    /// <summary>
    /// 播放状态对上：暂停就把在飞的动画全体按住，恢复播放再放开。
    /// 原来那套是靠墙上时钟自己飞，视频停了字还在走——这就是"不跟视频时间走"。
    /// </summary>
    private void SyncDanmakuMotion()
    {
        if (_tornDown)
        {
            return;
        }

        bool playing = _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
        foreach (DanmakuRun run in _danmakuRuns.ToArray())   // 放开可能顺手摘掉出屏的那条：照快照走
        {
            if (ReferenceEquals(run, _hoverRun))
            {
                continue;   // 指针正压着它：保持钉住，别把字从指针底下放跑
            }

            if (playing)
            {
                UnfreezeDanmaku(run);
            }
            else
            {
                FreezeDanmaku(run);
            }
        }
    }

    /// <summary>
    /// 跳转 / 改倍速之后，把每条动画拨回它该在的位置：位置 = 视频时间 − 这条的时间。
    /// 这是"跟着视频时间走"的正解——拖到哪儿、什么速率，都是算出来的，不靠积分慢慢推。
    /// 顺带把游标也摆到当前位置（往回拖不补中间那段）。
    /// </summary>
    private void SeekDanmaku(double positionSeconds)
    {
        if (_tornDown)
        {
            return;
        }

        ClearDanmakuHover();   // 位置全变了，指着的那条冻住的坐标也就作废了

        foreach (DanmakuRun run in _danmakuRuns.ToArray())   // 对表可能顺手摘掉该出屏的：照快照走
        {
            RetargetDanmaku(run, positionSeconds);
        }

        SyncDanmakuCursor(positionSeconds);
    }

    /// <summary>
    /// 挑一条不会跟人叠上的道。同一条道上，新字的头必须落在前一条的尾后面（字挨字，留 DanmakuGap 的空当）；
    /// 速度比前一条快时，还要保证在前一条飞出屏之前追不上它。三条道都挤着就返回 -1（那条先不显示，
    /// 比叠成一团强）。全部按**视频时间**算：弹幕本来就跑在视频时钟上，两边同一套坐标。
    /// </summary>
    private int PickDanmakuLane(double seconds, double width, double speed)
    {
        double layerWidth = DanmakuLayer.ActualWidth;
        int rows = DanmakuRows();
        int hoverLane = _hoverRun?.Lane ?? -1;

        // 从"上一条用过的道"的下一条开始轮：总从 0 号道找的话，三条道里永远只有第一条在干活，
        // "显示区域"改成两行/三行也看不出区别（用户报的"不管用"就是这个）
        for (int step = 0; step < rows; step++)
        {
            int lane = (_lastDanmakuLane + 1 + step) % rows;
            if (lane == hoverLane)
            {
                continue;   // 那条道上有一条被鼠标按着不动：别往它身上送新的
            }

            DanmakuRun? last = _danmakuLanes[lane].Last;
            if (last is null)
            {
                return lane;   // 这条道还空着
            }

            // 前一条被按住过就会落后一段（滞后），它的尾巴也在更右边——把这一段一并算进空当
            if (speed <= last.Speed)
            {
                // 不快于前一条：只要头挨着尾后面放，之后就永远不会追上
                if (seconds >= last.Item.Seconds + ((last.Width + DanmakuGap + last.LagPx) / last.Speed))
                {
                    return lane;
                }
            }
            else
            {
                // 快字：算到前一条完全飞出屏那一刻，它还没追进 DanmakuGap 里才安全
                // （追尾只可能发生在前一条还在屏上的时候，所以判据是"到那一刻还差多少时间"）
                double exit = last.Item.Seconds + ((layerWidth + last.Width + last.LagPx) / last.Speed);
                if (exit - seconds <= (layerWidth - DanmakuGap) / speed)
                {
                    return lane;
                }
            }
        }

        return -1;
    }

    /// <summary>
    /// 是不是自己发的：① 发送者 uid 跟登录账号对上（服务端翻页把同一条带回来也算，一起高亮）；
    /// ② 本次运行里自己发出去、id 在册的（uid 没记下时的兜底）。
    /// </summary>
    private bool IsMine(DanmakuItem item) =>
        (item.UserId.Length > 0 && string.Equals(item.UserId, Douyin.Feed.MyUid, StringComparison.Ordinal))
        || (item.DanmakuId.Length > 0 && _danmakuMineIds.Contains(item.DanmakuId));

    /// <summary>
    /// 只给自己的弹幕用的兜底落道：正常的"没空道就丢"不适用——挑那条最闲的道（最后一条最早入场的），
    /// 宁可短暂擦肩也不让"自己刚发的"静默消失。
    /// </summary>
    private int ForcedMineDanmakuLane()
    {
        int rows = DanmakuRows();
        int hoverLane = _hoverRun?.Lane ?? -1;
        int best = -1;
        double earliest = double.PositiveInfinity;
        for (int lane = 0; lane < rows; lane++)
        {
            if (lane == hoverLane)
            {
                continue;
            }

            DanmakuRun? last = _danmakuLanes[lane].Last;
            if (last is null)
            {
                return lane;
            }

            if (last.Item.Seconds < earliest)
            {
                earliest = last.Item.Seconds;
                best = lane;
            }
        }

        return best >= 0 ? best : 0;
    }

    /// <summary>
    /// 指针底下是哪条弹幕：层的留白不吃鼠标，所以命中自己算——位置 = 视频时间 − 这条的时间
    /// （动画本身回答不了"现在在哪儿"：动的是 RenderTransform，读回来的是基准值）。
    /// 从最后放的那条往前找（后放的压在上层），横向纵向都给 DanmakuHitSlop 的宽容。
    /// </summary>
    private DanmakuRun? DanmakuAt(Point p, out double left)
    {
        left = 0;
        if (_tornDown || !_danmakuOn || _danmakuRuns.Count == 0 || DanmakuLayer.ActualWidth <= 1)
        {
            return null;
        }

        double layerWidth = DanmakuLayer.ActualWidth;
        double layerHeight = DanmakuLayer.ActualHeight;
        double laneHeight = DanmakuFontSize() + 10;

        // 指针不在这一层里就当没指着。右侧评论面板是同一条 SplitView 的另一棵子树，
        // Pane 上的移动/点击也会冒到 Root（那里挂的是 handledEventsToo），坐标换算到本层后
        // x 已经越过右边界；而刚进场那条弹幕的 x 从右边界外起算、右缘能伸进 Pane 里，
        // 不加这道界限，鼠标在页签/列表上划一下就会把某条弹幕钉住点亮（点一下还会弹操作面板）。
        if (p.X < 0 || p.Y < 0 || p.X > layerWidth || p.Y > layerHeight)
        {
            return null;
        }

        for (int i = _danmakuRuns.Count - 1; i >= 0; i--)
        {
            DanmakuRun run = _danmakuRuns[i];

            // 正被指着的那条停着：用它冻住的位置；别的一律按"视频时间 − 这条的时间 + 滞后"算
            // （每条用自己的入场速度 run.Speed，跟它那条动画是同一个数）
            double x = DanmakuX(run);
            if (x > layerWidth + 1 || x + run.Width < -1)
            {
                continue;
            }

            double top = DanmakuLaneTop(run.Lane);
            if (p.X >= x - DanmakuHitSlop && p.X <= x + run.Width + DanmakuHitSlop
                && p.Y >= top - DanmakuHitSlop && p.Y <= top + laneHeight + DanmakuHitSlop)
            {
                left = x;
                return run;
            }
        }

        return null;
    }

    /// <summary>鼠标一动就重新认一次指针下是哪条：指着的那条按住并点亮，别的一律放开。</summary>
    private void OnDanmakuPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_danmakuFlyoutOpen)
        {
            return;   // 动作面板开着：点住的那条一直停着，别被鼠标划过就抢走
        }

        DanmakuRun? hit = DanmakuAt(e.GetCurrentPoint(DanmakuLayer).Position, out double left);
        if (ReferenceEquals(hit, _hoverRun))
        {
            return;
        }

        ClearDanmakuHover();
        if (hit is not null)
        {
            _hoverRun = hit;
            _hoverX = left;
            SetDanmakuHover(hit, true);
        }
    }

    /// <summary>鼠标离开舞台：把指着的那条放开——但动作面板开着的时候不许放（那条要一直停着）。</summary>
    private void OnDanmakuPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_danmakuFlyoutOpen)
        {
            return;   // 面板弹出/收回都会带一次"指针离开"，那条正被点着呢
        }

        ClearDanmakuHover();
    }

    /// <summary>点在弹幕上：这条**停住**、开它的动作面板，并且把这一下吃掉（别让视频那边再处理一次）。</summary>
    private void OnDanmakuTapped(object sender, TappedRoutedEventArgs e)
    {
        DanmakuRun? hit = DanmakuAt(e.GetPosition(DanmakuLayer), out double left);
        if (hit is null)
        {
            return;
        }

        e.Handled = true;

        // 悬停时它就已经钉住了：指针还压在同一条上就什么都别动。
        // 一放一按（Unfreeze → Retarget）会让它瞬间跳到"视频时间该在的位置"——悬停那几秒
        // 位置一直在背后算着，所以看起来就是"单击后它瞬移过去、flyout 也在新位置打开"。
        if (ReferenceEquals(_hoverRun, hit))
        {
            ShowDanmakuActions(hit);
            return;
        }

        // 指针没在上面（没动过鼠标就点、或换了一条）：显式钉一次。位置按视频时间算，
        // 跟它那条动画同一个数，所以这一下是原地钉住，不动。
        ClearDanmakuHover();
        _hoverRun = hit;
        _hoverX = left;
        SetDanmakuHover(hit, true);
        MfLog.Write($"app: 弹幕按住 x={left:F0}（层宽 {DanmakuLayer.ActualWidth:F0}，字宽 {hit.Width:F0}）");
        ShowDanmakuActions(hit);
    }

    /// <summary>点亮/放开一条：颜色与字重在这儿，"动/停"交给 FreezeDanmaku。</summary>
    private void SetDanmakuHover(DanmakuRun run, bool hot)
    {
        run.Label.Foreground = hot
            ? AppAccentBrush
            : new SolidColorBrush(Microsoft.UI.Colors.White);
        run.Label.FontWeight = hot ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.SemiBold;

        if (hot)
        {
            FreezeDanmaku(run);
        }
        else if (_player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing)
        {
            UnfreezeDanmaku(run);
        }
    }

    /// <summary>
    /// 把这条钉住：动画 Stop 掉、再把它的基准 X 设成"此刻该在的位置"，字就停在那儿不动了。
    /// **不用 <c>Storyboard.Pause()</c>**：那是时钟层的东西，对合成器动画不保证看得见停住；Stop + 基准值是硬的。
    /// 位置取自 <see cref="DanmakuX"/>（含滞后），所以这一下是**原地**钉住。
    /// </summary>
    private void FreezeDanmaku(DanmakuRun run)
    {
        if (run.Frozen)
        {
            return;
        }

        double x = DanmakuX(run);
        run.Story.Stop();
        run.Slide.X = x;
        run.Frozen = true;
        run.FrozenAtSeconds = _player.PlaybackSession.Position.TotalSeconds;
        if (ReferenceEquals(run, _hoverRun))
        {
            _hoverX = x;
        }
    }

    /// <summary>
    /// 放开：**从原地接着飞**（不往回弹）。按住这段时间视频时钟照走，欠下的位移记进滞后
    /// （<c>LagPx</c>）——这样它既没有瞬移，命中和钉住用的位置也仍然是一个数。
    /// 视频停着就继续钉着（媒体时钟没走，所以暂停本身不产生滞后）。
    /// </summary>
    private void UnfreezeDanmaku(DanmakuRun run)
    {
        if (!run.Frozen)
        {
            return;
        }

        double held = _player.PlaybackSession.Position.TotalSeconds - run.FrozenAtSeconds;
        if (held > 0)
        {
            run.LagPx += held * run.Speed;
        }

        run.Frozen = false;
        if (_player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
        {
            FreezeDanmaku(run);   // 视频没播，弹幕也不该走
            return;
        }

        ResumeFromCurrent(run);
    }

    /// <summary>
    /// 从字现在的位置接着飞：把动画的 From 改成当前位置再 Begin（不 Seek——Seek 会把它拉回
    /// "视频时间该在的位置"，那就是用户看到的那下瞬移）。
    /// </summary>
    private void ResumeFromCurrent(DanmakuRun run)
    {
        double x = run.Slide.X;
        if (x + run.Width <= 0)
        {
            RetireDanmaku(run);   // 按住期间已经整条出屏了
            return;
        }

        run.Move.From = x;
        run.Move.Duration = TimeSpan.FromSeconds((x + run.Width) / run.Speed);
        run.Story.SpeedRatio = DanmakuRate();
        run.Story.Begin();
    }

    /// <summary>
    /// 对回视频时间：滞后清零，从"视频时间该在的位置"重新起表。拖进度条、切倍速走它——
    /// 这两种情况本来就该让它回到视频钟上，所以这里的位移是**要**的。
    /// </summary>
    private void RetargetDanmaku(DanmakuRun run, double positionSeconds)
    {
        run.LagPx = 0;
        run.Frozen = false;

        double x = DanmakuLayer.ActualWidth - ((positionSeconds - run.Item.Seconds) * run.Speed);
        if (x + run.Width <= 0)
        {
            RetireDanmaku(run);   // 这一跳之后它早该出屏了
            return;
        }

        run.Move.From = x;
        run.Move.Duration = TimeSpan.FromSeconds((x + run.Width) / run.Speed);
        run.Story.SpeedRatio = DanmakuRate();
        run.Story.Begin();

        if (_player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
        {
            // 视频停着：起表就叫停，钉在这个位置（媒体时钟不走，滞后仍然是 0）
            run.Story.Stop();
            run.Slide.X = x;
            run.Frozen = true;
            run.FrozenAtSeconds = positionSeconds;
        }
    }

    /// <summary>
    /// 这条此刻该在的左沿：<c>视频时间 − 这条的时间 + 滞后</c>。
    /// 命中测试、钉住、接着飞全用这一个算法——三处是同一个数，就不会有"按住时跳一下"这种事。
    /// </summary>
    private double DanmakuX(DanmakuRun run) =>
        ReferenceEquals(run, _hoverRun) && run.Frozen
            ? _hoverX
            : DanmakuLayer.ActualWidth
                - ((_player.PlaybackSession.Position.TotalSeconds - run.Item.Seconds) * run.Speed)
                + run.LagPx;

    /// <summary>放开当前指着的那条（换条、指针移开、拆台都走它）。</summary>
    private void ClearDanmakuHover()
    {
        if (_hoverRun is null)
        {
            return;
        }

        DanmakuRun run = _hoverRun;
        _hoverRun = null;
        _hoverX = 0;
        SetDanmakuHover(run, false);
    }

    /// <summary>
    /// "这边到底有没有账号"：罐里没 sessionid，或者**真问过服务端**说没登（<see cref="NativeFeed.LoginVerified"/> 为 false）——
    /// 两者都算没账号。凡是要号的动作（发弹幕 / 点赞 / 删弹幕 / 稍后再看）先过这一道：
    /// 罐里有枚过期的 sessionid 时，光看 <c>IsLoggedIn</c> 会一直以为有账号，于是"没账号还照有账号的规矩弹面板"。
    /// </summary>
    private static bool NoAccount =>
        !Douyin.Feed.IsLoggedIn || Douyin.Feed.LoginVerified == false;

    /// <summary>
    /// 点开一条弹幕：上面一行内容，下面一行小按钮、**靠右**（点赞；自己的再加删除）。没账号就别弹这个面板——
    /// 弹了也只能拿服务端那句"用户未登录"，不如当场说清楚。
    /// </summary>
    private void ShowDanmakuActions(DanmakuRun run)
    {
        if (NoAccount)
        {
            Toast("登录之后才能操作弹幕");
            return;
        }

        var text = new RichTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 3,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 13,
            IsTextSelectionEnabled = false,
        };
        EmojiText.SetInlineSize(text, text.FontSize);
        EmojiText.SetText(text, run.Item.Text);

        var panel = new StackPanel { Spacing = 8, Width = 224 };
        panel.Children.Add(text);
        var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.Top };
        flyout.Opened += (_, e) => App.ApplyFlyoutTheme(flyout, e);   // 每次悬停新建一枚，同样得自己补主题
        _danmakuFlyoutOpen = true;
        flyout.Closed += (_, _) =>
        {
            _danmakuFlyoutOpen = false;
            ClearDanmakuHover();   // 面板收了才放开：开着的时候这条一直停着
        };

        // 赞过没有：接口的 digg_type 说一半，本次运行里刚点的说另一半
        bool liked = run.Item.Liked || _likedDanmakuIds.Contains(DanmakuKey(run.Item));
        var like = Small(LikeLabel(run.Item.Digg, liked));
        like.Click += (_, _) => ToggleDanmakuLike(run, like);

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        row.Children.Add(like);

        // 自己的弹幕：点赞 + 删除；别人的只有点赞——网页版那颗"举报"实测是安慰弹窗（点击只弹提示、连请求都不发，
        // 2026-10-16 十次全链路取证），不做假动作，已撤掉；细节见 API-MAP.md「举报」节。
        if (IsMine(run.Item) && run.Item.DanmakuId.Length > 0)
        {
            var del = Small("删除");
            del.Click += async (_, _) =>
            {
                if (await DeleteMineDanmaku(run, del))
                {
                    flyout.Hide();   // 删成了才收面板（没删成就留着，那行服务端原话还在）
                }
            };

            row.Children.Add(del);
        }

        panel.Children.Add(row);
        flyout.ShowAt(run.View);

        static Button Small(string label) => new()
        {
            Content = label,
            FontSize = 12,
            Padding = new Thickness(8, 3, 8, 3),
            MinWidth = 0,
            CornerRadius = new CornerRadius(6),
        };
    }

    /// <summary>
    /// 点赞键：真发接口（GET danmaku/digg，action_type=1 赞 / 0 取消，见 DouyinClient.DanmakuDiggUrl）。
    /// 服务端 <c>status_code == 0</c> 才改界面状态，失败就把服务端原话弹出来——不假装赞上了。
    /// 成功的这一下只在界面上 +1：接口回的 digg_count 是"别人赞的数"，我们自己那一发要等下次拉弹幕才带上。
    /// </summary>
    private async void ToggleDanmakuLike(DanmakuRun run, Button button)
    {
        string danmakuId = run.Item.DanmakuId;
        string awemeId = ItemId ?? string.Empty;
        if (danmakuId.Length == 0 || awemeId.Length == 0)
        {
            Toast("拿不到这条的身份（弹幕 id / 视频 id），赞不了");
            return;
        }

        string key = DanmakuKey(run.Item);
        bool liked = _likedDanmakuIds.Contains(key) || run.Item.Liked;

        button.IsEnabled = false;
        try
        {
            (bool ok, string note) = await Douyin.Feed.DanmakuDiggAsync(awemeId, danmakuId, !liked, CancellationToken.None);
            if (!ok)
            {
                Toast(note);
                return;
            }

            if (liked)
            {
                _likedDanmakuIds.Remove(key);
            }
            else
            {
                _likedDanmakuIds.Add(key);
            }

            button.Content = LikeLabel(run.Item.Digg, !liked);
            Toast(note);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    /// <summary>
    /// 删掉自己发的那条（写接口 delete_v2，user_type=1——我发的都是 1）：删成了才把本地痕迹一并清掉
    /// （在飞的即刻退场、时间轴不留给回放、身份册销号，见 ForgetMineDanmaku）；没删成就照实弹服务端原话。
    /// </summary>
    private async Task<bool> DeleteMineDanmaku(DanmakuRun run, Button button)
    {
        string danmakuId = run.Item.DanmakuId;
        if (danmakuId.Length == 0)
        {
            Toast("拿不到这条的身份（弹幕 id），删不了");
            return false;
        }

        button.IsEnabled = false;
        try
        {
            (bool ok, string note) = await Douyin.Feed.DanmakuDeleteAsync(danmakuId, CancellationToken.None);
            if (_tornDown)
            {
                return false;
            }

            if (!ok)
            {
                Toast(note);
                button.IsEnabled = true;
                return false;
            }

            MfLog.Write($"app: 弹幕删掉了 id={danmakuId}");
            Toast("已删除");
            ForgetMineDanmaku(danmakuId);
            return true;
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 删弹幕报错 " + ex.GetType().Name + " · " + ex.Message);
            Toast("删弹幕报错：" + ex.Message);
            button.IsEnabled = true;
            return false;
        }
    }

    /// <summary>
    /// 一条自己发的弹幕在服务端删掉之后，把本地痕迹清干净：在飞的即刻退场（先停表再摘）、
    /// 时间轴里别留着（拖回去不再出现；游标跟着挪）、身份册（_danmakuMineIds / _danmakuPostedIds）销号。
    /// </summary>
    private void ForgetMineDanmaku(string danmakuId)
    {
        foreach (DanmakuRun run in _danmakuRuns.ToArray())
        {
            if (string.Equals(run.Item.DanmakuId, danmakuId, StringComparison.Ordinal))
            {
                run.Story.Stop();
                RetireDanmaku(run);
            }
        }

        int at = _danmakuItems.FindIndex(x => string.Equals(x.DanmakuId, danmakuId, StringComparison.Ordinal));
        while (at >= 0)
        {
            _danmakuItems.RemoveAt(at);
            if (at < _danmakuCursorIndex)
            {
                _danmakuCursorIndex--;   // 摘掉的是游标前头那条：游标跟着往前挪一格
            }

            at = _danmakuItems.FindIndex(at, x => string.Equals(x.DanmakuId, danmakuId, StringComparison.Ordinal));
        }

        _danmakuMineIds.Remove(danmakuId);
        _danmakuPostedIds.Remove(danmakuId);
        _danmakuMineWaiting.RemoveAll(x => string.Equals(x.DanmakuId, danmakuId, StringComparison.Ordinal));
    }

    /// <summary>
    /// 点赞键上的字：操作名 + 点赞数，数来自接口的 digg_count。
    /// 赞成了才在这里 +1（服务端那份数要等下次拉弹幕才带上）；没成就照实弹服务端原话，数不动。
    /// </summary>
    private static string LikeLabel(int digg, bool liked) =>
        (liked ? "已赞 " : "点赞 ") + (liked ? digg + 1 : digg);

    /// <summary>弹幕的身份证：优先后端给的 danmaku_id，退而用文字。</summary>
    private static string DanmakuKey(DanmakuItem item) =>
        item.DanmakuId.Length > 0 ? item.DanmakuId : item.Text;

    // ===== 弹幕取数：换条重取第一页，之后跟着播放往后续 =====

    private static void OnItemIdChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var stage = (MfStageControl)d;
        // 换条第一拍：先把离开那条的播放位置补发出去（播放器还停在旧源上）。
        stage.ReportPlayProgress((string?)e.OldValue, force: true);
        stage.SwitchItem((string?)e.NewValue ?? string.Empty);
        // PreviewSprite 还没来（启动垫底的老条目就没有这枚 DP）：先按条目 id 试一次磁盘缓存。
        // 只有 PreviewSprite 为 null 才试，避免拿上一条的 URL 去存到新 id 名下。
        if (stage.PreviewSprite is null && !string.IsNullOrEmpty((string?)e.NewValue))
        {
            stage.PrefetchSeekPreview();
        }
    }

    /// <summary>
    /// 换了一条：弹幕清空重取（先要第一页，剩下的随播放进度要），右侧那排的"我点过没有"跟着重对
    /// （计数文字可能两条一模一样，光靠 OnRailChanged 触发不了，所以在这里主动对一次）。
    /// </summary>
    private void SwitchItem(string id)
    {
        // 换条：原画体积账属于上一条，先清（新的一条若也在原画档，LoadEffectiveSource/AttachBackend 会重探）。
        // 原画"失败过"的标记按条记，不用清——PickKey 是按 id 比对的。
        CancelOriginalSizeProbe();

        // 合集列表里"播放中"那一行的标记跟着换条走（列表可能还没取回来，遍历是空的也无妨）
        SyncMixCurrent(id);

        if (_collectFlyout.IsOpen)
        {
            _collectClosingVideoId = _collectFlyoutVideoId;
            _collectClosingSnapshot = _collectContent.SelectedFolders;
            _collectFlyout.Hide();
        }

        if (CommentMentionFlyout.IsOpen)
        {
            CommentMentionFlyout.Hide();
        }

        _mentionLoadCts?.Cancel();
        _mentionLoadGen++;
        _mentionInsertStart = -1;
        _mentionInsertEnd = -1;
        _collectLoadGen++;
        HideUserCard();   // 换条：评论列表要清空，弹在旧评论上的资料卡不能留着
        CancelCommentRequest();
        StashCommentSnapshot(_commentFor);   // 换走前先把上一条的评论收起来（同一舞台来回切还能命中）
        _sideScrollOffsets.Remove(SidePage.Comments);
        CommentRows.Clear();

        // 宿主的 Bind 先写置顶、x:Bind 把 ItemId 落下来才走到这里：条 id 对得上就说明这条置顶
        // 是给新条目的（置顶写在条目落位之前），保留并在新列表上重摆；对不上才是上一条留下的，清掉。
        bool keepPin = _pinnedCommentId.Length > 0
            && _pinnedItemId.Length > 0
            && string.Equals(_pinnedItemId, id, StringComparison.Ordinal);
        if (!keepPin)
        {
            _pinnedItemId = string.Empty;
            _pinnedReplyRevealKey = string.Empty;
            _pinnedCommentId = string.Empty;
            _pinnedAuthor = string.Empty;
            _pinnedText = string.Empty;
            _pinnedImageUrl = string.Empty;
            _pinnedAuthorSecUid = string.Empty;
        }

        _pinnedFallbackRow = null;

        ClearReplyTarget();
        _commentFor = string.Empty;
        _commentCursor = 0;
        _commentHasMore = false;
        _commentTotal = -1;
        ApplyCommentTotal();
        SetCommentStatus(string.Empty);
        _commentSkeletonFill = false;
        CommentScroll.Opacity = 1;
        HideCommentSkeleton();   // 换条：上一条的骨架先收，新的那一发会在 LoadCommentsAsync 里重新铺
        ApplyCommentsPreference();   // 用户手动开/关过就按记忆来；没选过就保持入口默认
        if (CommentSplit.IsPaneOpen && !TryRestoreCommentSnapshot(id))
        {
            _ = LoadCommentsAsync(reset: true, allowDisk: true);     // 面板开着就换这条的评论（有快照就还原，不发请求）
        }

        RefreshRail();
        ResetDanmaku(id);

        // 右侧「AI抖音」：换成这条视频的账（按 id 缓存；换回来时接着上次的总结与追问）
        AiWatch = id.Length > 0 ? ViewModels.AiWatchPanel.For(id) : null;

        // 幕外页拿到下一条：顺手预取它的评论首页（每个内存档位都做；预取不占快照缓存预算）
        if (Standby && !CommentSplit.IsPaneOpen)
        {
            PrefetchComments(id);
        }
    }

    /// <summary>换了一条：弹幕清空重取（先要第一页，剩下的随播放进度要）。</summary>
    private void ResetDanmaku(string id)
    {
        _danmakuItems.Clear();
        _danmakuPostedIds.Clear();
        _danmakuCursorIndex = 0;
        _danmakuNextStart = 0;
        _danmakuFor = string.Empty;
        _danmakuPushed = false;
        ClearDanmaku();

        if (_tornDown || id.Length == 0)
        {
            return;
        }

        _danmakuFor = id;

        // 冷启动先铺磁盘里的第一页（0ms 起），让头 32 秒的弹幕在动画一开始就位，
        // 不必等 danmaku/get_v2。网络那一发仍照常发，回来按 DanmakuId 去重合并。
        DanmakuPage? disk = Service.DanmakuDiskCache.Load(id);
        if (disk is not null && disk.Items.Count > 0)
        {
            _danmakuItems.AddRange(disk.Items);
            _danmakuItems.Sort(static (a, b) => a.Seconds.CompareTo(b.Seconds));
            _danmakuNextStart = disk.NextStartMs;
        }

        _ = FetchDanmakuAsync(id, 0);
    }

    /// <summary>
    /// 取一页弹幕（startMs 起，接口一页给 32 秒窗口）。回来时还认这条才收下：按时间插进表里、
    /// 记下下一页从哪儿起。取不到只写进 mf.log，界面上不吵——弹幕没有就是没有。
    /// </summary>
    private async Task FetchDanmakuAsync(string id, long startMs)
    {
        if (_danmakuLoading || _tornDown)
        {
            return;
        }

        _danmakuLoading = true;
        try
        {
            // 与弹幕并行取表情表，不要求先打开评论/表情面板；表晚到时 EmojiText 会刷新场上的码。
            _ = EnsureEmojiAsync();
            DanmakuPage page = await Task.Run(() => Douyin.Feed.DanmakuPageAsync(id, startMs, CancellationToken.None));
            if (_tornDown || !string.Equals(_danmakuFor, id, StringComparison.Ordinal))
            {
                return;   // 已经换到别的条了，这一页作废
            }

            if (page.Items.Count > 0)
            {
                // 磁盘可能已铺了第一页：按 DanmakuId 去重，只补没有的（续页 id 一般不重，但首屏会重叠）。
                HashSet<string> have = new(_danmakuItems.Select(static x => x.DanmakuId), StringComparer.Ordinal);
                foreach (DanmakuItem item in page.Items)
                {
                    if (item.DanmakuId.Length == 0 || have.Add(item.DanmakuId))
                    {
                        _danmakuItems.Add(item);
                    }
                }

                _danmakuItems.Sort(static (a, b) => a.Seconds.CompareTo(b.Seconds));
                // 第一页（0ms 起）落盘：冷启动先铺它，不等网络。续页不覆盖。
                if (startMs == 0)
                {
                    Service.DanmakuDiskCache.Save(id, page);
                }
            }

            _danmakuNextStart = page.NextStartMs;
            MfLog.Write($"app: 弹幕 +{page.Items.Count} 条（共 {_danmakuItems.Count}）· 下一页 {(page.NextStartMs > 0 ? page.NextStartMs + "ms" : "到头")}");
        }
        catch (Exception ex)
        {
            MfLog.Write("app: 弹幕取不到：" + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            _danmakuLoading = false;
        }
    }

    /// <summary>
    /// 捞等待队列里"自己的弹幕"：还有空道就正常落道；落后播放钟超过 6 秒还挤着，就走兜底硬上。
    /// 每 250ms 一拍由 PumpDanmaku 调；落道成功的那条在 PushDanmakuCore 里出队，失败的自留队里。
    /// </summary>
    private void FlushMineDanmaku(double positionSeconds)
    {
        foreach (DanmakuItem item in _danmakuMineWaiting.ToArray())
        {
            PushDanmakuCore(item, allowQueue: positionSeconds - item.Seconds <= 6);
        }
    }

    /// <summary>
    /// 250ms 一拍的吐字：把"时间到了"的推进层里（一跳最多 6 条，拖到远处也不会一次糊满屏）；
    /// 往回拖（seek）就把游标重摆；手里的快放完了（离末尾不足 30 秒）顺手去要下一页。
    /// 候场那条页面不上屏，但游标照样跟着走，免得它上台时把攒下的全吐出来。
    /// </summary>
    private void PumpDanmaku(double positionSeconds)
    {
        if (_tornDown || !_danmakuOn)
        {
            return;
        }

        // 等道的那几条"自己的弹幕"：每拍来捞一次（没取到弹幕的视频也要捞——所以放在条数判断前面）
        if (_danmakuMineWaiting.Count > 0)
        {
            FlushMineDanmaku(positionSeconds);
        }

        if (_danmakuItems.Count == 0)
        {
            return;
        }

        if (_danmakuCursorIndex > 0 && _danmakuCursorIndex <= _danmakuItems.Count
            && _danmakuItems[_danmakuCursorIndex - 1].Seconds > positionSeconds + 0.5)
        {
            SyncDanmakuCursor(positionSeconds);   // 往回拖了：不补中间的
            return;
        }

        int pushed = 0;
        while (_danmakuCursorIndex < _danmakuItems.Count
            && _danmakuItems[_danmakuCursorIndex].Seconds <= positionSeconds
            && pushed < 6)
        {
            DanmakuItem due = _danmakuItems[_danmakuCursorIndex];
            if (due.DanmakuId.Length == 0 || !_danmakuPostedIds.Remove(due.DanmakuId))
            {
                if (!_standby)
                {
                    PushDanmaku(due);
                }
            }

            _danmakuCursorIndex++;
            pushed++;
        }

        // 手里的窗口快放完了（下一页的起点离当前位置不足 20 秒）才去要下一段。
        // 判据必须看**窗口**（_danmakuNextStart），不能看"最后一条弹幕的时间"：
        // 没人打弹幕的那段视频里，最后一条永远停在开头，那个判据会每秒触发一发（实测爬到 608000ms）。
        if (_danmakuNextStart > 0 && !_danmakuLoading && _danmakuFor.Length > 0
            && _danmakuNextStart - (positionSeconds * 1000) < 20000)
        {
            _ = FetchDanmakuAsync(_danmakuFor, _danmakuNextStart);
        }
    }

    /// <summary>把游标摆到该从哪儿接着吐：第一条时间 ≥ 当前位置的。</summary>
    private void SyncDanmakuCursor(double positionSeconds)
    {
        int index = 0;
        while (index < _danmakuItems.Count && _danmakuItems[index].Seconds < positionSeconds)
        {
            index++;
        }

        _danmakuCursorIndex = index;
    }

    /// <summary>行数：设置那一档 0/1/2 → 1/2/3 行。</summary>
    private int DanmakuRows() => Math.Clamp(_danmakuRows + 1, 1, 3);

    /// <summary>字体：较小/适中/较大 → 14/17/21 px。</summary>
    private double DanmakuFontSize() => _danmakuFont switch { 0 => 14, 1 => 17, _ => 21 };

    /// <summary>速度：较慢/适中/较快 → 90/140/200 px/s。</summary>
    private double DanmakuSpeed() => _danmakuSpeed switch { 0 => 90, 1 => 140, _ => 200 };

    /// <summary>第 n 行的上沿：贴画面上缘 12px 起，行高跟着字体走。</summary>
    private double DanmakuLaneTop(int lane) => 12 + lane * (DanmakuFontSize() + 10);

    /// <summary>
    /// 四项设置改了就落到在飞的那些字上：字号与不透明度当场改；行数与速度另走两条路
    /// （挑道轮着来——见 <see cref="PickDanmakuLane"/>；场上这批当场换速——见 <see cref="ApplyDanmakuSpeed"/>）。
    /// </summary>
    private void ApplyDanmakuSettings()
    {
        if (_tornDown)
        {
            return;
        }

        double size = DanmakuFontSize();
        foreach (DanmakuRun run in _danmakuRuns)
        {
            run.Label.FontSize = size;
            run.Label.Opacity = _danmakuOpacity;
        }

        DanmakuLayer.Visibility = _danmakuOn ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 速度档改了：**场上这批**也当场换到新速度。每条的入场速度跟着换，然后从它现在的位置接着飞。
    /// 不按视频钟重摆（那就是 <see cref="RetargetDanmaku"/>）——那样改速度的一瞬间整屏的字会横向跳一下。
    /// 两边差出来的那截记进滞后：<c>位置 = 视频时间该在的位置 + 滞后</c>（见 <see cref="DanmakuX"/>），
    /// 于是命中、钉住、接着飞用的还是同一个数，脚底下也不动。
    /// 被钉住的那条只换速度：它停着是正常状态（按住/面板开着/视频停着），放开时自会按新速度走。
    /// </summary>
    private void ApplyDanmakuSpeed()
    {
        if (_tornDown)
        {
            return;
        }

        double speed = DanmakuSpeed();
        double position = _player.PlaybackSession.Position.TotalSeconds;
        double layerWidth = DanmakuLayer.ActualWidth;
        foreach (DanmakuRun run in _danmakuRuns.ToArray())   // 接着飞可能顺手摘掉该出屏的：照快照走
        {
            // 动画正写在 X 上（停着的也有基准值）：读回来就是它此刻在屏上的位置
            double x = run.Slide.X;
            run.Speed = speed;

            // 账要按新速度重算一笔，位置才仍然等于像素（"位置 = 视频钟 + 滞后"，命中/钉住都读这一个数）。
            // 停着的那条也一样要算：它的像素不动，但命中框算出来不能跟它停的地方差一截。
            run.LagPx = x - layerWidth + ((position - run.Item.Seconds) * speed);

            if (!run.Frozen)
            {
                ResumeFromCurrent(run);   // 从原地接着飞（不重摆）：整屏不跳，速度当场就变
            }
        }
    }

    /// <summary>在飞的一条：一条合成器动画 + 它属于视频里的第几秒（同步与交互都靠它）。</summary>
    private sealed class DanmakuRun(
        FrameworkElement view,
        DanmakuText label,
        TranslateTransform slide,
        Storyboard story,
        DoubleAnimation move,
        DanmakuItem item,
        int lane,
        double width,
        double speed)
    {
        /// <summary>层里那个壳（普通弹幕就是文字本身；自己的弹幕是套了高亮框的 Border）。</summary>
        public FrameworkElement View { get; } = view;

        /// <summary>壳里的文字：悬停变色、改字号都落在它身上（Border 没有 Foreground）。</summary>
        public DanmakuText Label { get; } = label;

        public TranslateTransform Slide { get; } = slide;

        public Storyboard Story { get; } = story;

        /// <summary>改 X 的那条动画：从"当前位置"接着飞时要改它的 From 与 Duration。</summary>
        public DoubleAnimation Move { get; } = move;

        public DanmakuItem Item { get; } = item;

        /// <summary>它在第几条道上（命中测试要按道的上沿算）。</summary>
        public int Lane { get; } = lane;

        /// <summary>入场时量下来的字宽。</summary>
        public double Width { get; set; } = width;

        /// <summary>
        /// 这条的入场速度（px/s）。默认入场时量下来就定了；**改速度档时要连它带位置一起换**
        /// （<see cref="ApplyDanmakuSpeed"/> 里先改它、再 RetargetDanmaku 重摆）——
        /// 只改一边的话，算出来的位置跟动画就不是一个数了。
        /// </summary>
        public double Speed { get; set; } = speed;

        /// <summary>现在是不是被钉住不动（鼠标压着、面板开着、或者视频暂停中）。</summary>
        public bool Frozen { get; set; }

        /// <summary>
        /// 被按住这段时间攒下的**滞后**（像素）：位置 = 视频时间该在的位置 + 滞后。
        /// 放开时就从原地接着走，不把欠的位移一次性补上（不然会看到往回弹一下）。
        /// </summary>
        public double LagPx { get; set; }

        /// <summary>钉住那一刻的视频时间（秒）：放开时用它算滞后（视频暂停期间媒体时钟不走，所以暂停不产生滞后）。</summary>
        public double FrozenAtSeconds { get; set; }
    }

    /// <summary>开关动了：先把值写进 MVVM（持久化那一侧），依赖属性再跟着走。</summary>
    private void OnAutoPlayToggled(object sender, RoutedEventArgs e)
    {
        if (_autoPlaySyncing)
        {
            return;
        }

        AppSettings().AutoPlay = AutoPlayToggle.IsOn;
        AutoPlay = AutoPlayToggle.IsOn;
    }

    /// <summary>「自动播放」动了：写设置，并决定这一张贴现在要不要重新起表。</summary>
    private void OnImageAutoToggled(object sender, RoutedEventArgs e)
    {
        if (_imagePlaybackSyncing)
        {
            return;
        }

        _imageAutoAdvance = ImageAutoToggle.IsOn;
        AppSettings().ImageAutoPlay = _imageAutoAdvance;
        RefreshImageMusicPlaybackPolicy(rearmStatic: false);

        _imageDwell.Stop();
        if (!_imageAutoAdvance || ImageGallery.Visibility != Visibility.Visible)
        {
            return;
        }

        // 交回宿主没人接、就等这一下开关的：当场续，别再走三秒表 → 交回宿主那一圈
        if (_handoffStalled)
        {
            RestartImageCycle();
            return;
        }

        // 实况已经播完停在尾帧：连播但只有一张图且带 BGM 时，等曲终事件再交接。
        if (LiveClipSettled())
        {
            if (WaitForSingleImageMusicEnd())
            {
                return;
            }

            if (!AdvanceImageCycle())
            {
                RestartImageCycle();
            }

            return;
        }

        // 实况正在台上就等它播完自己推进；其余（静态、实况还没装载）按静态重新起三秒表
        ArmImageDwell(asStill: LiveVideo.Visibility != Visibility.Visible);
    }

    /// <summary>「循环播放」动了：写设置；已经停在尾帧等它的（宿主没下一条）当场续上。</summary>
    private void OnImageLoopToggled(object sender, RoutedEventArgs e)
    {
        if (_imagePlaybackSyncing)
        {
            return;
        }

        _imageLoop = ImageLoopToggle.IsOn;
        AppSettings().ImageLoop = _imageLoop;

        if (!_imageLoop)
        {
            return;
        }

        // 已经停在尾帧等它的：宿主没下一条的那笔账走整帖续上；单这一张播完收起来的就地重放
        if (_handoffStalled)
        {
            RestartImageCycle();
        }
        else if (LiveClipSettled() && !WaitForSingleImageMusicEnd())
        {
            ReplayLiveClip();
        }
    }

    /// <summary>把图文那两枚开关的勾与镜像字段对齐（启动装载那一路，回灌不写回设置）。</summary>
    private void SyncImagePlaybackToggles()
    {
        _imagePlaybackSyncing = true;
        ImageAutoToggle.IsOn = _imageAutoAdvance;
        ImageLoopToggle.IsOn = _imageLoop;
        _imagePlaybackSyncing = false;
    }

    /// <summary>
    /// 全应用共享的设置视图模型。XAML 里那几个**只读显示**（音量百分比之类）直接 x:Bind 它，
    /// 值变了自己会动——不在代码里戳控件（用户 2026-10-14 点名要求）。
    /// </summary>
    public ViewModels.AppSettingsViewModel Settings => AppSettings();

    /// <summary>
    /// 全应用共享的设置视图模型：音量/连播这些持久化项直接写它。
    /// 页面那边还挂着双向绑定（把设置灌回控件这条方向），这里只是把"用户改的值"这条路走实，
    /// 不指望绑定的回写方向——2026-10-13 用户点名要求"要写进 MVVM"。
    /// </summary>
    private static ViewModels.AppSettingsViewModel AppSettings() =>
        ((App)Application.Current).ViewModel.AppSettingsVM;

    /// <summary>
    /// 连播设置变了（含启动装载、另一条页面改的、设置页改的）：把开关的勾和播放行为一起对上。
    /// 换台时新上场那页正是靠这条把勾补齐——以前它是页面本地字段，所以会"有时候显示不对"。
    /// </summary>
    private static void OnAutoPlaySettingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var stage = (MfStageControl)d;
        stage._autoPlay = (bool)e.NewValue;
        stage.SyncAutoPlayToggle();
        stage.RefreshImageMusicPlaybackPolicy(rearmStatic: true);
    }

    /// <summary>
    /// 连播的唯一真值在共享设置；舞台的 _autoPlay 是显示/分支用的镜像。
    /// 页面缓存、x:Bind 回灌和设置页改动都可能让镜像落后，统一从这里对齐。
    /// </summary>
    private void SyncAutoPlayFromSettings()
    {
        bool autoPlay = AppSettings().AutoPlay;
        _autoPlay = autoPlay;
        if (AutoPlay != autoPlay)
        {
            AutoPlay = autoPlay;
        }
        SyncAutoPlayToggle();
        RefreshImageMusicPlaybackPolicy(rearmStatic: true);
    }

    /// <summary>
    /// 把开关的勾与 <see cref="_autoPlay"/> 对齐。构造函数收尾也要调一次：
    /// 依赖属性是 x:Bind 装的，可能比开关本身先到位，那一下开关还没建出来，只能等树建好再补。
    /// </summary>
    private void SyncAutoPlayToggle()
    {
        if (AutoPlayToggle is null || AutoPlayToggle.IsOn == _autoPlay)
        {
            return;
        }

        _autoPlaySyncing = true;
        AutoPlayToggle.IsOn = _autoPlay;
        _autoPlaySyncing = false;
    }

    /// <summary>
    /// 弹幕开关设置变了（启动装载、另一页改的、设置页改的）：把镜像字段与层一起对上。
    /// 跟连播一个套路——控件里那个 bool 只是镜像，真值在共享设置 VM 里。
    /// </summary>
    private static void OnDanmakuOnSettingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var stage = (MfStageControl)d;
        stage.ApplyDanmakuOn((bool)e.NewValue);
        stage.SyncDanmakuToggle();
    }

    /// <summary>把开关的勾与 <see cref="_danmakuOn"/> 对齐（我们自己拨的勾，_danmakuSyncing 挡住写回）。</summary>
    private void SyncDanmakuToggle()
    {
        if (DanmakuToggle is null || DanmakuToggle.IsChecked == _danmakuOn)
        {
            return;
        }

        _danmakuSyncing = true;
        DanmakuToggle.IsChecked = _danmakuOn;
        _danmakuSyncing = false;
    }

    /// <summary>
    /// 开关的真动作：层亮/收、在飞的清掉、再开时从当前播放点接着吐。
    /// 树还没建出来就只记值——构造函数收尾会再调一次（依赖属性有可能比控件先到位）。
    /// </summary>
    private void ApplyDanmakuOn(bool on)
    {
        _danmakuOn = on;

        if (DanmakuLayer is null)
        {
            return;
        }

        DanmakuLayer.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on)
        {
            ClearDanmaku();
            return;
        }

        // 再开时从当前播放点接着吐：不然关这一会儿攒下的会一次性糊满屏
        SyncDanmakuCursor(_player.PlaybackSession.Position.TotalSeconds);
    }

    /// <summary>倍速滑杆动了：拖动过程中每一拍都当场应用到播放会话，按钮与弹层里的数值跟着走。</summary>
    private void OnSpeedSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_speedSyncing)
        {
            return;
        }

        _rate = Math.Clamp(Math.Round(e.NewValue, 1), SpeedMin, SpeedMax);
        ApplyRate();
    }

    /// <summary>倍速是播放会话级状态，换台后新源会回到 1x，所以起播时也补一遍。</summary>
    private void ApplyRate()
    {
        double rate = Math.Clamp(_rate, SpeedMin, SpeedMax);

        try
        {
            _player.PlaybackSession.PlaybackRate = rate;
        }
        catch (Exception ex)
        {
            // 片子/解码器不吃这个速率：界面照实报当前值，别因为一次设置失败把交互打断
            MfLog.Write("app: 倍速设置失败 " + ex.GetType().Name + " · " + ex.Message);
        }

        string text = rate.ToString("0.##") + "x";
        SpeedLabel.Text = text;
        SpeedValueText.Text = text;

        // 回灌滑杆别再触发一次 ValueChanged（拖动中的值可能带浮点尾巴，按 0.1 抹平后写回）
        _speedSyncing = true;
        SpeedSlider.Value = rate;
        _speedSyncing = false;

        // 在飞的弹幕按新速率重新对表（SpeedRatio 跟着倍速，位置用视频时间重算）
        SeekDanmaku(_player.PlaybackSession.Position.TotalSeconds);
    }
}
