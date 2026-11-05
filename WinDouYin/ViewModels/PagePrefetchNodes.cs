using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace WinDouYin.ViewModels;

/// <summary>
/// 预读取勾选树上的一片叶子＝一个二级页（分类）。
/// <see cref="Key"/> 是落进 settings.json 的那串「页/分类」，<see cref="Label"/> 直接抄各页页签上那几个字
/// （精选/短剧的页签名本来就是取数层里的中文常量，直播那 9 枚走 resw——同一页里两处说法必须一模一样）。
/// </summary>
public sealed partial class PrefetchItemViewModel : ObservableObject
{
    private readonly Action<string, bool> _onChecked;

    public PrefetchItemViewModel(string key, string label, Action<string, bool> onChecked)
    {
        Key = key;
        Label = label;
        _onChecked = onChecked;
    }

    public string Key { get; }

    public string Label { get; }

    /// <summary>勾没勾。改成 true 就把这一键登记进设置账，false 就摘掉（<see cref="AppSettingsViewModel"/> 里落盘）。</summary>
    [ObservableProperty]
    public partial bool IsChecked { get; set; }

    partial void OnIsCheckedChanged(bool value) => _onChecked(Key, value);
}

/// <summary>
/// 预读取勾选树上的一枚一级页面：手下一排二级页，外加一枚「全选」。
/// 全选那枚是三态的——底下全勾上才亮勾、一个都没勾就是空、勾了一半显示横杠。
/// 横杠不是用户点出来的（点一下只会落到"全勾"或"全不勾"），它只由这一组的实际勾选算出来。
/// </summary>
public sealed partial class PrefetchGroupViewModel : ObservableObject
{
    public PrefetchGroupViewModel(string title, IEnumerable<PrefetchItemViewModel> items)
    {
        Title = title;
        Items = [.. items];
        foreach (PrefetchItemViewModel item in Items)
        {
            item.PropertyChanged += (_, _) => OnPropertyChanged(nameof(IsChecked));
        }
    }

    /// <summary>卡片标题：与各页在左栏/页签上的名字同一枚 resw 键（<c>Nav_*</c>），两处说法不许分家。</summary>
    public string Title { get; }

    public ObservableCollection<PrefetchItemViewModel> Items { get; }

    /// <summary>这一组有没有被勾到一半——设置页拿它决定「全选」那枚显示勾、空还是横杠。</summary>
    public bool? IsChecked
    {
        get
        {
            int checkedCount = Items.Count(i => i.IsChecked);
            if (checkedCount == 0)
            {
                return false;
            }

            return checkedCount == Items.Count ? true : null;
        }
        set
        {
            if (value is not bool want)
            {
                // 中间态不是点出来的，收到就什么都不做（真收到是 WinUI 把三态轮到了 null）
                return;
            }

            // 一片一片走各自的回调：键集合是事实源，这里不绕过它去改叶子
            foreach (PrefetchItemViewModel item in Items)
            {
                item.IsChecked = want;
            }

            OnPropertyChanged(nameof(IsChecked));
        }
    }

    /// <summary>整组回写（从盘上装载、重置设置）：一片一片按键认领。</summary>
    public void Apply(Func<string, bool> keyIsChecked)
    {
        foreach (PrefetchItemViewModel item in Items)
        {
            item.IsChecked = keyIsChecked(item.Key);
        }

        OnPropertyChanged(nameof(IsChecked));
    }
}
