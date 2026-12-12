using System.ComponentModel;
using Microsoft.UI.Xaml.Media;
using WinDouYin.Contracts;

namespace WinDouYin.ViewModels;

/// <summary>收藏夹悬浮面板里的一行：id/名字/作品数/封面 + 复选框状态（未勾选是每次打开时的初始态）。</summary>
public sealed partial class CollectFolderRow : INotifyPropertyChanged
{
    // 36px 缩略图按近 3 倍解码，高 DPI 下也清楚；别把整张竖封面解进内存。
    private const int CoverDecodeWidth = 96;

    // CheckBox.IsChecked 是 bool?：null 会画成"半勾"。初始态必须是明确的未勾选。
    private bool? _isChecked = false;

    public CollectFolderRow(CollectFolder folder)
    {
        Id = folder.Id;
        Name = folder.Name;
        Count = folder.Count;
        CountText = WinDouYin.CountText.Format(folder.Count) + " 个作品";
        // collects/list 自带的 collects_cover 常滞后；这里只拿它铺缩略图，不逐夹再发请求。
        Cover = folder.Cover.Length > 0 ? ImageDiskCache.Decode(folder.Cover, CoverDecodeWidth) : null;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; }

    public string Name { get; }

    public int Count { get; }

    public string CountText { get; }

    /// <summary>收藏夹封面缩略图；接口没给封面时为 null，XAML 用系统文件夹字形垫底。</summary>
    public ImageSource? Cover { get; }

    public bool? IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value)
            {
                return;
            }

            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
    }
}
