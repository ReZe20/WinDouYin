using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Controls;

/// <summary>弹幕正文：用现成的官方表情解析器排文字与图片，整块仍随宿主的合成器动画移动。</summary>
public sealed partial class DanmakuText : UserControl
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(DanmakuText), new PropertyMetadata(string.Empty));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public DanmakuText()
    {
        InitializeComponent();
    }

    // 弹幕要先量宽再落道；x:Bind 默认等 Loading，提前更新才能量到真实文字与表情宽度。
    internal void PrepareForMeasure() => Bindings.Update();
}
