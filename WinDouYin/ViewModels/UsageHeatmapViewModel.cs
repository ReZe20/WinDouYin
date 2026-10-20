using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinDouYin.Service;

namespace WinDouYin.ViewModels;

/// <summary>热力图的一格：哪一天、累计看了多久、用什么底色。</summary>
public sealed class UsageHeatmapDay
{
    public UsageHeatmapDay(DateOnly date, double seconds, Brush fill)
    {
        Date = date;
        Seconds = seconds;
        Fill = fill;
        Tooltip = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            + " · " + (seconds > 0 ? "看了 " + UsageHeatmapViewModel.DurationText(seconds) : "没有观看");
    }

    public DateOnly Date { get; }

    public double Seconds { get; }

    public Brush Fill { get; }

    public string Tooltip { get; }
}

/// <summary>热力图的一列（一周，周日起到周六；最后一周可能不满 7 天）。</summary>
public sealed class UsageHeatmapWeek
{
    /// <summary>ItemsRepeater.ItemsSource 走 WinRT 向量：这里必须是 ObservableCollection，
    /// 用 IReadOnlyList 会在 x:Bind 设置源时抛 "Argument 'source' is not a supported vector"。</summary>
    public UsageHeatmapWeek(IEnumerable<UsageHeatmapDay> days) => Days = new ObservableCollection<UsageHeatmapDay>(days);

    public ObservableCollection<UsageHeatmapDay> Days { get; }
}

/// <summary>
/// 本人主页的“使用热力图”：近一年每天累计看了多久（按实际播放计时）。
/// 数据只来自本机 <see cref="UsageStore"/>，不拿账号侧历史（history/read 一页 20 条，一年回填不现实）。
/// 颜色分五档：0 / 1-9 分钟 / 10-29 分钟 / 30-59 分钟 / 60 分钟以上；
/// 图例只写“少 → 多”，具体时长在格子的 tooltip 里。
/// </summary>
public sealed partial class UsageHeatmapViewModel : INotifyPropertyChanged
{
    private const int DaysShown = 365;

    private static readonly Brush LightEmpty = BrushOf("#EBEDF0");
    private static readonly Brush Light1 = BrushOf("#9BE9A8");
    private static readonly Brush Light2 = BrushOf("#40C463");
    private static readonly Brush Light3 = BrushOf("#30A14E");
    private static readonly Brush Light4 = BrushOf("#216E39");
    private static readonly Brush DarkEmpty = BrushOf("#2D333B");
    private static readonly Brush Dark1 = BrushOf("#0E4429");
    private static readonly Brush Dark2 = BrushOf("#006D32");
    private static readonly Brush Dark3 = BrushOf("#26A641");
    private static readonly Brush Dark4 = BrushOf("#39D353");

    private string _summary = string.Empty;
    private string _note = string.Empty;
    private Visibility _noteVisibility = Visibility.Visible;
    private Brush _emptyBrush = LightEmpty;
    private Brush _level1Brush = Light1;
    private Brush _level2Brush = Light2;
    private Brush _level3Brush = Light3;
    private Brush _level4Brush = Light4;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<UsageHeatmapWeek> Weeks { get; } = [];

    /// <summary>“近一年看过 12 小时 40 分钟 · 50 天有记录”。</summary>
    public string Summary => _summary;

    /// <summary>数据从哪天开始记的；本机账本还没满一年时这句话要留着。</summary>
    public string Note => _note;

    public Visibility NoteVisibility => _noteVisibility;

    public Brush EmptyBrush => _emptyBrush;
    public Brush Level1Brush => _level1Brush;
    public Brush Level2Brush => _level2Brush;
    public Brush Level3Brush => _level3Brush;
    public Brush Level4Brush => _level4Brush;

    /// <summary>重算整张图；页面进本人主页、切回本人主页、系统主题变了都调它。</summary>
    public void Refresh()
    {
        IReadOnlyDictionary<string, double> secondsByDay = UsageStore.Snapshot();
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        DateOnly start = today.AddDays(-(DaysShown - 1));
        bool dark = Application.Current.RequestedTheme == ApplicationTheme.Dark;

        _emptyBrush = dark ? DarkEmpty : LightEmpty;
        _level1Brush = dark ? Dark1 : Light1;
        _level2Brush = dark ? Dark2 : Light2;
        _level3Brush = dark ? Dark3 : Light3;
        _level4Brush = dark ? Dark4 : Light4;

        double total = 0;
        int activeDays = 0;
        for (DateOnly day = start; day <= today; day = day.AddDays(1))
        {
            double seconds = secondsByDay.GetValueOrDefault(Key(day));
            if (seconds > 0)
            {
                total += seconds;
                activeDays++;
            }
        }

        _summary = total > 0
            ? "近一年看过 " + DurationText(total) + " · " + activeDays + " 天有记录"
            : "还没有观看记录";

        DateOnly? earliest = null;
        foreach (string key in secondsByDay.Keys)
        {
            if (DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly one)
                && (earliest is null || one < earliest))
            {
                earliest = one;
            }
        }

        if (UsageStore.RecordRejected)
        {
            _note = "本机记录未能通过校验（可能被改动过或已损坏），已从今天重新累计";
            _noteVisibility = Visibility.Visible;
        }
        else if (earliest is null)
        {
            _note = "从本版本开始累计：播放时按实际时长计时";
            _noteVisibility = Visibility.Visible;
        }
        else if (earliest.Value > start)
        {
            _note = "本机从 " + earliest.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                + " 开始记录，之前的日期留空";
            _noteVisibility = Visibility.Visible;
        }
        else
        {
            _note = string.Empty;
            _noteVisibility = Visibility.Collapsed;
        }

        // 从起始日所在那一周的周日开画，保证每列 7 行；最后一周只到今天。
        DateOnly gridStart = start.AddDays(-(int)start.DayOfWeek);
        Weeks.Clear();
        var current = new List<UsageHeatmapDay>(7);
        for (DateOnly day = gridStart; day <= today; day = day.AddDays(1))
        {
            double seconds = day >= start ? secondsByDay.GetValueOrDefault(Key(day)) : 0;
            current.Add(new UsageHeatmapDay(day, seconds, BrushFor(seconds, dark)));
            if (current.Count == 7)
            {
                Weeks.Add(new UsageHeatmapWeek(current));
                current.Clear();
            }
        }

        if (current.Count > 0)
        {
            Weeks.Add(new UsageHeatmapWeek(current));
        }

        NotifyAll();
    }

    /// <summary>五档按“当天累计分钟数”分：0 / &lt;10 / &lt;30 / &lt;60 / 60+。</summary>
    private static Brush BrushFor(double seconds, bool dark)
    {
        return seconds switch
        {
            <= 0 => dark ? DarkEmpty : LightEmpty,
            < 600 => dark ? Dark1 : Light1,
            < 1800 => dark ? Dark2 : Light2,
            < 3600 => dark ? Dark3 : Light3,
            _ => dark ? Dark4 : Light4,
        };
    }

    /// <summary>账本里存的是秒，界面按分钟/小时说话；不足一分钟给秒，避免“看了 0 分钟”。</summary>
    public static string DurationText(double seconds)
    {
        long total = (long)Math.Round(seconds);
        if (total < 60)
        {
            return Math.Max(total, 1) + " 秒";
        }

        long minutes = (total + 30) / 60;
        if (minutes < 60)
        {
            return minutes + " 分钟";
        }

        long hours = minutes / 60;
        long rest = minutes % 60;
        return rest == 0 ? hours + " 小时" : hours + " 小时 " + rest + " 分钟";
    }

    private static string Key(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static SolidColorBrush BrushOf(string hex)
    {
        string text = hex.TrimStart('#');
        byte a = 255;
        byte r = Convert.ToByte(text[..2], 16);
        byte g = Convert.ToByte(text.Substring(2, 2), 16);
        byte b = Convert.ToByte(text.Substring(4, 2), 16);
        return new SolidColorBrush(Windows.UI.Color.FromArgb(a, r, g, b));
    }

    private void NotifyAll()
    {
        foreach (string name in Names)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    private static readonly string[] Names =
    [
        nameof(Weeks), nameof(Summary), nameof(Note), nameof(NoteVisibility),
        nameof(EmptyBrush), nameof(Level1Brush), nameof(Level2Brush), nameof(Level3Brush), nameof(Level4Brush),
    ];
}
