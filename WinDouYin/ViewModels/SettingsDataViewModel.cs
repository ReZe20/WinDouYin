using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinDouYin.Service;

namespace WinDouYin.ViewModels;

/// <summary>
/// 分类占比里的一行：色点、名字、大小、占总数据的百分比（组合条的段宽直接取 Percent）。
/// 行对象每次统计后整批重建，属性只读、界面按 OneTime 绑。
/// </summary>
public sealed partial class DataUsageRow : ObservableObject
{
    public DataUsageRow(AppDataKind kind, string label, long bytes, double percent, SolidColorBrush accent, bool alternate)
    {
        Kind = kind;
        Label = label;
        SizeText = SettingsDataViewModel.FormatSize(bytes);
        ShareText = SettingsDataViewModel.FormatPercent(percent);
        Percent = percent;
        Accent = accent;
        CanClear = AppDataCleanup.CanClear(kind);
        AlternateVisibility = alternate ? Visibility.Visible : Visibility.Collapsed;
    }

    public AppDataKind Kind { get; }

    /// <summary>这一类能不能在页面上清：账号凭据、聊天记录、设置记录永远不行。</summary>
    public bool CanClear { get; }

    /// <summary>隔行底色：奇数行显示一层 ThemeResource 底色，偶数行透明。</summary>
    public Visibility AlternateVisibility { get; }

    /// <summary>按钮文字（模板里没有 x:Uid 的空间，从 Strings 取同一份）。</summary>
    public string ClearText => Strings.Get("Settings_DataClear");

    public string Label { get; }

    public string SizeText { get; }

    /// <summary>占总数据的百分比，已含「&lt;0.1%」这种写法。</summary>
    public string ShareText { get; }

    /// <summary>占总数据的百分比数值（0–100），组合条的宽度由它换算。</summary>
    public double Percent { get; }

    public SolidColorBrush Accent { get; }

}

/// <summary>
/// 设置→数据那页的账：总量、所在磁盘的占比、各分类占总量多少。
///
/// 默认只统计；每类可重建缓存由 <see cref="AppDataCleanup"/> 清理。
/// 扫描必须在线程池上跑（整棵树可能有几十万个文件），回来这一拍在 UI 线程上换掉集合。
/// 组合条用「百分比单位 + Viewbox 缩放」，不依赖页面宽度，也不会把内容撑出窗口。
/// </summary>
public partial class SettingsDataViewModel : ObservableObject
{
    /// <summary>分类色板：中明度、明暗两种主题都读得清，相邻两类色相差得开。</summary>
    private static readonly SolidColorBrush[] Palette =
    [
        new(ColorOf("#4C8DFF")),
        new(ColorOf("#22B573")),
        new(ColorOf("#F59F00")),
        new(ColorOf("#E8590C")),
        new(ColorOf("#7048E8")),
        new(ColorOf("#12A6C8")),
        new(ColorOf("#C2255C")),
        new(ColorOf("#37B24D")),
        new(ColorOf("#8A94A6")),
        new(ColorOf("#6C757D")),
        new(ColorOf("#5F3DC4")),
        new(ColorOf("#B8860B")),
    ];

    private bool _scanned;

    public SettingsDataViewModel()
    {
        RootPath = AppDataUsage.Root;
    }

    /// <summary>数据目录的完整路径（「打开数据目录」用它）。</summary>
    public string RootPath { get; }

    public ObservableCollection<DataUsageRow> Categories { get; } = [];

    [ObservableProperty]
    public partial bool IsScanning { get; set; }

    [ObservableProperty]
    public partial long TotalBytes { get; set; }

    [ObservableProperty]
    public partial string DriveName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial long DriveTotalBytes { get; set; }

    [ObservableProperty]
    public partial long DriveFreeBytes { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = Strings.Get("Settings_DataNotScanned");

    /// <summary>总量读数：还没统计过时是一根横线，别让人看成 0 字节。</summary>
    [ObservableProperty]
    public partial string TotalText { get; set; } = "—";

    [ObservableProperty]
    public partial string DriveLineText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial Visibility EmptyVisibility { get; set; } = Visibility.Collapsed;

    /// <summary>统计中置灰「重新统计」，避免叠两发同时扫同一棵树。</summary>
    public bool CanRescan => !IsScanning;

    partial void OnIsScanningChanged(bool value) => OnPropertyChanged(nameof(CanRescan));


    /// <summary>首次进页自动扫一次；之后进页（页面实例被 Frame 缓存）不再重扫，点按钮才重来。</summary>
    public async Task ScanAsync()
    {
        if (IsScanning)
        {
            return;
        }

        IsScanning = true;
        StatusText = Strings.Get("Settings_DataScanning");
        if (!_scanned)
        {
            EmptyVisibility = Visibility.Collapsed;
        }

        try
        {
            AppDataUsageReport report = await Task.Run(() => AppDataUsage.Scan());
            Apply(report);
        }
        catch (Exception ex)
        {
            MfLog.Write("data-usage: 统计失败 " + ex.Message);
            StatusText = Strings.Get("Settings_DataFailed");
        }
        finally
        {
            _scanned = true;
            IsScanning = false;
        }
    }

    /// <summary>把一发结果搬上界面。数字与集合都在这儿换，绑定只认属性。</summary>
    private void Apply(AppDataUsageReport report)
    {
        TotalBytes = report.TotalBytes;
        DriveName = report.DriveName;
        DriveTotalBytes = report.DriveTotalBytes;
        DriveFreeBytes = report.DriveFreeBytes;

        TotalText = FormatSize(report.TotalBytes);

        // 容量与占比合成一句：总量下面只留一行，窄窗口允许折行
        long used = report.DriveTotalBytes - report.DriveFreeBytes;
        DriveLineText = report.DriveTotalBytes > 0
            ? report.DriveName + " 盘 · 共 " + FormatSize(report.DriveTotalBytes)
              + "，可用 " + FormatSize(report.DriveFreeBytes)
              + " · 占整块磁盘 " + FormatPercent(report.TotalBytes * 100d / report.DriveTotalBytes)
              + (used > 0 ? "，占已用空间 " + FormatPercent(report.TotalBytes * 100d / used) : string.Empty)
            : Strings.Get("Settings_DataDriveUnknown");

        Categories.Clear();
        for (int i = 0; i < report.Categories.Count; i++)
        {
            AppDataCategory category = report.Categories[i];
            double percent = report.TotalBytes > 0
                ? category.Bytes * 100d / report.TotalBytes
                : 0d;
            Categories.Add(new DataUsageRow(
                category.Kind,
                category.Label,
                category.Bytes,
                percent,
                Palette[i % Palette.Length],
                alternate: i % 2 == 1));
        }

        EmptyVisibility = Categories.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        StatusText = Strings.Get("Settings_DataScanned") + " · "
            + DateTime.Now.ToString("HH:mm", CultureInfo.CurrentCulture);
    }


    /// <summary>
    /// 清理一类缓存。清完重新统计，把实际释放量写进状态行——用户不用自己再点一次「重新统计」。
    /// 被占用的文件会被 <see cref="AppDataCleanup"/> 跳过，重新统计后的数字就是真实剩余。
    /// </summary>
    public async Task ClearAsync(DataUsageRow row)
    {
        if (!AppDataCleanup.CanClear(row.Kind))
        {
            return;
        }

        StatusText = Strings.Get("Settings_DataClearing");
        long freed = await AppDataCleanup.ClearAsync(row.Kind);
        await ScanAsync();
        StatusText = Strings.Get("Settings_DataCleared") + " " + FormatSize(freed)
            + " · " + DateTime.Now.ToString("HH:mm", CultureInfo.CurrentCulture);
    }

    /// <summary>字节数按 1024 进位；过 1 TB 再进一档，免得一块 2TB 的盘写成「1861.9 GB」。</summary>
    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 * 1024
            => (bytes / (1024d * 1024 * 1024 * 1024)).ToString("F2", CultureInfo.CurrentCulture) + " TB",
        >= 1024L * 1024 * 1024 => (bytes / (1024d * 1024 * 1024)).ToString("F1", CultureInfo.CurrentCulture) + " GB",
        >= 1024L * 1024 => (bytes / (1024d * 1024)).ToString("F1", CultureInfo.CurrentCulture) + " MB",
        >= 1024 => (bytes / 1024d).ToString("F1", CultureInfo.CurrentCulture) + " KB",
        _ => bytes.ToString(CultureInfo.CurrentCulture) + " B",
    };

    /// <summary>百分比：十以上取整，其余留一位，低于 0.1 写「&lt;0.1%」——空条也得有一句可读的。</summary>
    public static string FormatPercent(double percent)
    {
        if (percent <= 0)
        {
            return "0%";
        }

        if (percent < 0.1)
        {
            return "<0.1%";
        }

        return percent >= 10
            ? percent.ToString("F0", CultureInfo.CurrentCulture) + "%"
            : percent.ToString("F1", CultureInfo.CurrentCulture) + "%";
    }

    /// <summary>#RRGGBB 换成画刷色；色板只有这一处要解析，不引颜色库。</summary>
    private static Windows.UI.Color ColorOf(string hex) => Windows.UI.Color.FromArgb(
        255,
        Convert.ToByte(hex.Substring(1, 2), 16),
        Convert.ToByte(hex.Substring(3, 2), 16),
        Convert.ToByte(hex.Substring(5, 2), 16));
}
