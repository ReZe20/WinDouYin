using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Views;

/// <summary>
/// AI 页：douyin.com/aisearch 落地页的 WinUI 3 重绘。页面不带数据，只做两件本地动作——
/// 「新对话」清空输入与深度思考、点推荐卡把那句问题填进输入框；
/// 发送与图片按官方空态摆成禁用（AI 链路没有端点可接）。排布与取值全在 XAML。
/// </summary>
public sealed partial class AiPage : Page
{
    public AiPage()
    {
        InitializeComponent();
    }

    private void OnNewChatClick(object sender, RoutedEventArgs e)
    {
        ComposerInput.Text = string.Empty;
        DeepThinkToggle.IsChecked = false;
        ComposerInput.Focus(FocusState.Programmatic);
    }

    /// <summary>卡上的 <c>Tag</c> 就是那句问题的元素名，取回来填进输入框——不自动提交，让用户改。</summary>
    private void OnRecommendClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string questionName })
        {
            return;
        }

        if (FindName(questionName) is not TextBlock question)
        {
            return;
        }

        ComposerInput.Text = question.Text;
        ComposerInput.Select(question.Text.Length, 0);
        ComposerInput.Focus(FocusState.Programmatic);
    }
}
