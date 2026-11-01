using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.Contracts;
using WinDouYin.ViewModels;

namespace WinDouYin.Controls;

/// <summary>
/// 聊天栏一行的模板分档：说话（主文色）、进场（三级色，压一档）、公告（二级色）、
/// 礼物与点赞（强调色）。颜色由各模板绑语义笔刷，深浅主题各自成立，
/// 这里只按 <see cref="LiveChatRow.Kind"/> 挑一份，不碰任何具体颜色。
/// XAML 激活要求 public 无参构造 + sealed partial（与项目里其它转换器同一口径）。
/// </summary>
public sealed partial class LiveChatTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Chat { get; set; }

    public DataTemplate? Join { get; set; }

    public DataTemplate? Notice { get; set; }

    public DataTemplate? Accent { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) =>
        item is LiveChatRow row
            ? row.Kind switch
            {
                LiveChatKind.Join => Join,
                LiveChatKind.Notice => Notice,
                LiveChatKind.Gift or LiveChatKind.Like => Accent,
                _ => Chat,
            }
            : Chat;
}
