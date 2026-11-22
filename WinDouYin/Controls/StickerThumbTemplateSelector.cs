using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.ViewModels;

namespace WinDouYin.Controls;

/// <summary>
/// 贴纸格只实例化真正需要的那一层：静图走 Image，动图才建 AnimatedSticker。
/// 同一模板里并排放 Image 与 AnimatedSticker、用 Visibility 二选一，会让每枚静图
/// 也创建一个 Skia 画布；最近页一次铺十几格时，这些空画布是最没必要的主线程开销。
/// </summary>
public sealed partial class StickerThumbTemplateSelector : DataTemplateSelector
{
    public DataTemplate? StaticTemplate { get; set; }

    public DataTemplate? AnimatedTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) =>
        item is StickerItem { AnimationUrl.Length: > 0 }
            ? AnimatedTemplate
            : StaticTemplate;

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) =>
        SelectTemplateCore(item);
}
