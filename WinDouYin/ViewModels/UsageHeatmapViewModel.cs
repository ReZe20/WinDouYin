using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using WinDouYin.Service;

namespace WinDouYin.ViewModels;

/// <summary>热力图的一格：哪一天、累计看了多久、强调色那层铺多浓。</summary>
public sealed class UsageHeatmapDay
{
    public UsageHeatmapDay(DateOnly date, double seconds, double fillOpacity)
    {
        Date = date;
        Seconds = seconds;
        FillOpacity = fillOpacity;
        // 右边界锚在今天之后，最右一列（本周）会带出几天"还没到"的日子——那几天不能报"没有观看"。
        string tail = date > DateOnly.FromDateTime(DateTime.Now)
            ? "还没到"
            : seconds > 0 ? "看了 " + UsageHeatmapViewModel.DurationText(seconds) : "没有观看";
        Tooltip = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " · " + tail;
    }

    public DateOnly Date { get; }

    public double Seconds { get; }

    /// <summary>0（那天没看，只留中性底那一层）/ 0.25 / 0.5 / 0.75 / 1。
    /// 底色与填充色都由 XAML 那侧的 ThemeResource 给（<c>ControlFillColorSecondary</c> 与
    /// <c>AccentFillColorDefault</c>＝Windows 强调色），这里只报浓淡：换主题、换用户的强调色都不用重算这张图。</summary>
    public double FillOpacity { get; }

    public string Tooltip { get; }
}

/// <summary>
/// 月份标签的一枚：<b>每列一枚</b>，不该亮的列给空串。
/// 为什么每列都占一格而不是只装亮着的那几枚：格子行与标签行各是一台 <c>ItemsRepeater</c> 配
/// <c>UniformGridLayout</c>，两台的列数与间距一致才能对齐——标签按列铺满，第 k 枚天生落在第 k 列底下。
/// 早先那套"只装亮着的 + 前面垫一段算出来的空白"会漂：额度按 60 DIP 记、字实际只有 30 上下，
/// 一枚偏一点累积下来月份就落错列（2026-10-21 实测）。
/// </summary>
public sealed record UsageHeatmapMonthLabel(string Text);

/// <summary>
/// 本人主页的“使用热力图”：<b>按年份</b>画那一年每天累计看了多久（按实际播放计时）。
/// 一年一档是右边那颗年份选项换来的口径（2026-10-21 口述“过长可以链接下一年，即使那一年没有数据”）：
/// 跨度不再靠“把整条接长”去顶，换年就是换一档。
/// 画布用 <c>UniformGridLayout</c> + <c>ItemsStretch=Uniform</c> <b>按可用宽铺满</b>：格子等比放大且保持正方形，
/// <b>不经 <c>Viewbox</c></b>——那颗 0xC0000005 实测过"Viewbox 与这台 repeater 同树就炸，
/// 与旁边有没有第二台并排 repeater 无关"（仓库笔记第 50 条），所以"铺满"改由布局自己算尺寸。
/// 格子与标签各是一台 <c>ItemsRepeater</c>：格子<b>按行优先平铺</b>（一行 = 同一个星期几跨全年，七行铺完），
/// 标签按列铺一行，两台的 <c>MaximumRowsOrColumns</c> 都是列数、同一个列间距，才对得齐。
/// 画布按整周排，每一列的第一行都是周日。
/// <b>右边界锚在"今天"</b>（2026-10-22 口述"右边永远是最新的、今天的；倘若用户延伸长度至超过已有，
/// 则左边填充以前的，越长越填充以前的，即使没有"）：所选那一年还没过完时，最右一列就是今天所在的这一周，
/// 年尾那几个月不再占着一排空格子把今天往左推；列数仍按整年的周数给（52~54），
/// 缺出来的那几列<b>往左补</b>——补的是真日子（邻年的），有账就画、没账也照样画空。
/// 只有"还没到的那一年"（明年）不锚：它整条都是空的，照整年的 Jan 1–Dec 31 排。
/// 汇总那句只认<b>选定那一年</b>，与画出去的列数、左边补了多少都没关系。
/// 数据只来自本机 <see cref="UsageStore"/>，不拿账号侧历史（history/read 一页 20 条，一年回填不现实）。
/// 浓淡分五档：0 / 1-9 分钟 / 10-29 分钟 / 30-59 分钟 / 60 分钟以上，走 Windows 强调色
/// （<c>AccentFillColorDefault</c> 那一层，浓淡由每格的 FillOpacity 报）；
/// 图例只写“少 → 多”，具体时长在格子的 tooltip 里。
/// </summary>
public sealed partial class UsageHeatmapViewModel : INotifyPropertyChanged
{
    /// <summary>一格的<b>最小</b>尺寸与行列间距：XAML 那侧 <c>UniformGridLayout</c> 的
    /// <c>MinItemWidth/MinItemHeight/MinRowSpacing/MinColumnSpacing</c> 必须与这两个数一致。
    /// <c>ItemsStretch=Uniform</c> 会按可用宽把格子等比放大到铺满，所以实际边长 ≥ 这个 16，
    /// 但比例与间距照这两个数走。</summary>
    public const double CellSize = 16;
    public const double ColumnSpacing = 4;
    public const double ColumnPitch = CellSize + ColumnSpacing;

    /// <summary>一列几天 = 几行（周日起到周六），<c>UniformGridLayout.MaximumRowsOrColumns</c> 就是这个数。</summary>
    public const int DaysPerColumn = 7;

    /// <summary>年份选项最远往前列几年：防一本被写花的账（掺进 1900 年）把选项列满屏。</summary>
    private const int MaxYearBack = 5;

    private int _year = DateOnly.FromDateTime(DateTime.Now).Year;
    private int _columnCount;
    private string _summary = string.Empty;
    private string _note = string.Empty;
    private Visibility _noteVisibility = Visibility.Visible;

    /// <summary>账本内容 + 年份 + 当天日期的指纹：没变就一个格子都不重建（进页会连调两次，第二发是空转）。
    /// 年份必须进指纹——不然换到一本同样总数的空年份会被判成"图没变"。</summary>
    private string _stamp = string.Empty;

    /// <summary>同一时刻可能有多发在飞（进页一发、身份对齐后一发、换年一发）：只让最新那发落地。</summary>
    private int _refreshGen;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>一整年的格子，<b>按行优先平铺</b>（一行 = 同一个星期几跨全年，共七行：周日那行、周一那行……）。
    /// ItemsRepeater.ItemsSource 走 WinRT 向量：必须是 ObservableCollection，交 IReadOnlyList 会在
    /// x:Bind 设源时抛 "Argument 'source' is not a supported vector"。下面 MonthLabels 同理。</summary>
    public ObservableCollection<UsageHeatmapDay> Days { get; } = [];

    /// <summary>月份标签，<b>每列一枚</b>（不该亮的给空串），列数与 <see cref="Days"/> 的列数一致才能对齐。</summary>
    public ObservableCollection<UsageHeatmapMonthLabel> MonthLabels { get; } = [];

    /// <summary>右边那颗年份选项的候选：账本最早年（最远退 <see cref="MaxYearBack"/> 年）到今年，
    /// 再带上明年——明年一格数据都没有也照列，选它就是一整年空格子。</summary>
    public ObservableCollection<int> Years { get; } = [];

    /// <summary>当前看的是哪一年。</summary>
    public int Year => _year;

    /// <summary>当前年在候选里的第几档。
    /// XAML 那侧绑的是 <c>ComboBox.SelectedIndex</c> 而不是 <c>SelectedItem</c>：
    /// 编译绑定要类型对得上，<c>int</c> 去顶 <c>object</c> 那条装箱转换在 x:Bind 里不可靠，
    /// 而 SelectedIndex 本身就是 int，绑它零风险。候选不在（刚换号、列表重排）就报 0。</summary>
    public int YearIndex
    {
        get
        {
            int index = Years.IndexOf(_year);
            return index < 0 ? 0 : index;
        }
    }

    /// <summary>这一年的列数（= 周数，52~54）。两台 <c>UniformGridLayout</c> 的
    /// <c>MaximumRowsOrColumns</c> 都绑这个数：一行放满列数，行数自然就是七（周日到周六），
    /// 而朝向 Horizontal 时"非滚动方向"就是横向——ItemsStretch 铺的正是它。</summary>
    public int ColumnCount => _columnCount;

    /// <summary>“2026 年看过 12 小时 40 分钟 · 50 天有记录”。</summary>
    public string Summary => _summary;

    /// <summary>那一年没数据、或本机账本还没到那一年时，这句要留着说明为什么是空的。</summary>
    public string Note => _note;

    public Visibility NoteVisibility => _noteVisibility;

    /// <summary>换年份：立刻重画那一年。只认 <see cref="Years"/> 里给出的年份，
    /// 且与当前相同就当没这回事——选项被程序改选时也会走一发，不收口就会自转一圈。</summary>
    public void SelectYear(int year)
    {
        if (year == _year || !Years.Contains(year))
        {
            return;
        }

        _year = year;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Year)));
        _ = RefreshAsync();
    }

    /// <summary>
    /// 重算整张图。读账本（第一次要逐条解 AES-GCM + 读 JSON）与那年几百格对象的构建都在线程池，
    /// UI 线程只做最后那一次集合替换——进本人主页、切回本人主页、换号、换年份各调一次。
    /// 颜色那侧不用管主题（ThemeResource 自己跟），所以换主题不必重算。
    /// </summary>
    public async Task RefreshAsync()
    {
        int gen = ++_refreshGen;
        int year = _year;
        HeatmapSnapshot shot = await Task.Run(() => BuildSnapshot(year));
        if (gen != _refreshGen || string.Equals(shot.Stamp, _stamp, StringComparison.Ordinal))
        {
            return;   // 又发了一发（让新的落地），或账本没长、日子没翻、年没换：一格都不用重建
        }

        _stamp = shot.Stamp;
        _summary = shot.Summary;
        _note = shot.Note;
        _noteVisibility = shot.NoteVisibility;
        _columnCount = shot.Columns;

        if (shot.Year != _year)
        {
            // 请求的那年不在候选里（比如账本换了、年被挤出去）：以算出来的这年为准，选项跟着走
            _year = shot.Year;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Year)));
        }

        Days.Clear();
        foreach (UsageHeatmapDay day in shot.Days)
        {
            Days.Add(day);
        }

        MonthLabels.Clear();
        foreach (UsageHeatmapMonthLabel label in shot.Labels)
        {
            MonthLabels.Add(label);
        }

        if (!Years.SequenceEqual(shot.Years))
        {
            Years.Clear();
            foreach (int offered in shot.Years)
            {
                Years.Add(offered);
            }
        }

        NotifyAll();
    }

    /// <summary>线程池那一半：只碰纯 CLR 对象（ObservableCollection 不是 DependencyObject，可以在后台建）。</summary>
    private static HeatmapSnapshot BuildSnapshot(int requestedYear)
    {
        IReadOnlyDictionary<string, double> secondsByDay = UsageStore.Snapshot();
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        int thisYear = today.Year;

        DateOnly? earliest = null;
        foreach (string key in secondsByDay.Keys)
        {
            if (DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly one)
                && (earliest is null || one < earliest))
            {
                earliest = one;
            }
        }

        // 候选年：最早那笔所在年（不认账本被写花，最远退 MaxYearBack 年）到今年，再带明年。
        int first = earliest is null
            ? thisYear - 1
            : Math.Max(Math.Min(earliest.Value.Year, thisYear), thisYear - MaxYearBack);
        if (first > thisYear)
        {
            first = thisYear;
        }

        List<int> years = [];
        for (int y = first; y <= thisYear + 1; y++)
        {
            years.Add(y);
        }

        int year = years.Contains(requestedYear) ? requestedYear : thisYear;

        DateOnly jan1 = new(year, 1, 1);
        DateOnly dec31 = new(year, 12, 31);

        // 整年按周取齐后的两头：先算出"这一年该有几列"，再决定这一条条带从哪天排到哪天。
        DateOnly calStart = jan1.AddDays(-(int)jan1.DayOfWeek);
        DateOnly calEnd = dec31.AddDays(-(int)dec31.DayOfWeek + 6);
        int columns = (calEnd.DayNumber - calStart.DayNumber + 1 + DaysPerColumn - 1) / DaysPerColumn;

        // 右边界锚在"今天"那一周（2026-10-22 口述"右边永远是最新的、今天的"）：
        // 年还没过完就别把 Jan·Feb… 之外的空月份摆在右边，格子数照整年给，缺口一律<b>往左补</b>——
        // 左边补出来的是更早的真日子（邻年的），有账就画、没账也照画（"越长越填充以前的，即使没有"）。
        // 明年那种"整条都还没到"的不锚：锚了会把去年的记录画进"明年"这一档，直接按整年排空格子。
        DateOnly todayWeekEnd = today.AddDays(6 - (int)today.DayOfWeek);
        DateOnly gridEnd = year <= thisYear && todayWeekEnd < calEnd ? todayWeekEnd : calEnd;
        DateOnly gridStart = gridEnd.AddDays(-(columns * DaysPerColumn - 1));

        // 汇总只认这一年内、且已经过去的日子：还没到的那几个月不能算进"看过多久"。
        DateOnly countedEnd = dec31 < today ? dec31 : today;
        double total = 0;
        int activeDays = 0;
        if (jan1 <= countedEnd)
        {
            for (DateOnly day = jan1; day <= countedEnd; day = day.AddDays(1))
            {
                double seconds = secondsByDay.GetValueOrDefault(Key(day));
                if (seconds > 0)
                {
                    total += seconds;
                    activeDays++;
                }
            }
        }

        string summary = total > 0
            ? year + " 年看过 " + DurationText(total) + " · " + activeDays + " 天有记录"
            : year + " 年还没有观看记录";

        string note;
        Visibility noteVisibility;
        if (year > thisYear)
        {
            note = year + " 年还没到，格子先空着";
            noteVisibility = Visibility.Visible;
        }
        else if (UsageStore.RecordRejected)
        {
            note = "本机账本有日期没能通过校验（可能被改动过），那些日期已丢弃，其余照常";
            noteVisibility = Visibility.Visible;
        }
        else if (earliest is null)
        {
            note = "从本版本开始累计：播放时按实际时长计时";
            noteVisibility = Visibility.Visible;
        }
        else if (earliest.Value > gridStart)
        {
            note = "本机从 " + Key(earliest.Value) + " 开始记录，之前的日期留空";
            noteVisibility = Visibility.Visible;
        }
        else if (year == thisYear && today.DayOfWeek != DayOfWeek.Saturday)
        {
            // 本周只剩今天之后那几天是空的（右边锚的就是今天这一周），说清那几格为什么空。
            note = "最右一列是本周，今天之后的那几天还没到，留空";
            noteVisibility = Visibility.Visible;
        }
        else
        {
            note = string.Empty;
            noteVisibility = Visibility.Collapsed;
        }

        // 先按<b>列优先</b>建（一天接一天，七天一列）：标签要按列找"这一列里有没有某个月的 1 号"，这个顺序最省事。
        var byColumn = new List<UsageHeatmapDay>();
        for (DateOnly day = gridStart; day <= gridEnd; day = day.AddDays(1))
        {
            double seconds = secondsByDay.GetValueOrDefault(Key(day));
            byColumn.Add(new UsageHeatmapDay(day, seconds, OpacityFor(seconds)));
        }

        // gridEnd 取在周六、往左退整数周，理论上必然整除；真被写花的账弄歪了，就按进位留一列短的。
        columns = (byColumn.Count + DaysPerColumn - 1) / DaysPerColumn;

        // 布局那侧要<b>行优先</b>（一行 = 同一个星期几跨全年）：UniformGridLayout 只有朝向是 Horizontal 时，
        // ItemsStretch 那句"fill the available space in the non-scrolling direction"才落在横向上——
        // 上一版按列优先 + Orientation=Vertical，非滚动方向成了竖向，横向就永远铺不满（2026-10-22）。
        var days = new List<UsageHeatmapDay>(byColumn.Count);
        for (int row = 0; row < DaysPerColumn; row++)
        {
            for (int column = 0; column < columns; column++)
            {
                int index = column * DaysPerColumn + row;
                if (index < byColumn.Count)
                {
                    days.Add(byColumn[index]);
                }
            }
        }

        // 标签按列铺一枚（不该亮的空串）：列数与格子那台一致，两台的列才会一格对一格。
        var labels = new List<UsageHeatmapMonthLabel>(columns);
        for (int k = 0; k < columns; k++)
        {
            labels.Add(new UsageHeatmapMonthLabel(MonthLabelFor(byColumn, k, year)));
        }

        string stamp = year.ToString(CultureInfo.InvariantCulture) + "|" + Key(today)
            + "|" + secondsByDay.Count.ToString(CultureInfo.InvariantCulture)
            + "|" + total.ToString("F0", CultureInfo.InvariantCulture)
            + "|" + (earliest is null ? "-" : Key(earliest.Value))
            + "|" + (UsageStore.RecordRejected ? "1" : "0");
        return new HeatmapSnapshot(year, columns, days, labels, years, summary, note, noteVisibility, stamp);
    }

    private sealed record HeatmapSnapshot(
        int Year,
        int Columns,
        List<UsageHeatmapDay> Days,
        List<UsageHeatmapMonthLabel> Labels,
        List<int> Years,
        string Summary,
        string Note,
        Visibility NoteVisibility,
        string Stamp);

    /// <summary>第 <paramref name="column"/> 列该报什么：
    /// ① 这一列里有<b>选定那一年</b>某个月的 1 号 → 报"N月"（一列七天，最多撞上一个 1 号）；
    /// ② 落在左边补出来的那段（邻年）里的 1 月 1 号 → 报"yyyy年"，别的邻年月份一律不报——
    ///    否则同一条带上会出现两个"10月"，看着像画错了；
    /// ③ 最左那一列本身就在邻年（前面没有别的标记）→ 补一枚"yyyy年"，让左边那段空白的来历说得清。</summary>
    private static string MonthLabelFor(List<UsageHeatmapDay> days, int column, int year)
    {
        int from = column * DaysPerColumn;
        int to = Math.Min(from + DaysPerColumn, days.Count);
        for (int i = from; i < to; i++)
        {
            DateOnly date = days[i].Date;
            if (date.Day != 1)
            {
                continue;
            }

            if (date.Year == year)
            {
                return date.Month + "月";
            }

            if (date.Month == 1)
            {
                return date.Year + "年";
            }
        }

        if (column == 0 && to > from && days[from].Date.Year != year)
        {
            return days[from].Date.Year + "年";
        }

        return string.Empty;
    }

    /// <summary>五档按“当天累计分钟数”分：0 / &lt;10 / &lt;30 / &lt;60 / 60+，报成强调色那层的浓淡。</summary>
    private static double OpacityFor(double seconds) => seconds switch
    {
        <= 0 => 0,
        < 600 => 0.25,
        < 1800 => 0.5,
        < 3600 => 0.75,
        _ => 1,
    };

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

    private void NotifyAll()
    {
        foreach (string name in Names)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    private static readonly string[] Names =
    [
        nameof(Days), nameof(MonthLabels), nameof(ColumnCount), nameof(Year), nameof(YearIndex), nameof(Summary), nameof(Note), nameof(NoteVisibility),
    ];
}
