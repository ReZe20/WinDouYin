using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Controls;

/// <summary>
/// 悬停即手型光标的按钮：给"裸元素当按钮"的地方用——评论区的头像/昵称就是这一类，
/// 它们不画底色、不画描边（官方的头像与昵称也没有任何按钮外框），"能点"这件事交给
/// 手型光标 + 停一下弹出来的资料卡来说，不再用一层方框去暗示。
/// <para>
/// Windows 的手型光标只能由子类在内部设（<see cref="Microsoft.UI.Xaml.UIElement.ProtectedCursor"/> 是 protected），
/// 所以这里开一层薄子类；视频区那块"整片可点"的手型层见 <see cref="HandCursorLayer"/>。
/// 另外注意：桌面按钮默认是箭头光标，只有这一类**没有外框**的入口才需要换手型——带底色的按钮不必套它。
/// </para>
/// </summary>
public partial class HandCursorButton : Button
{
    /// <summary>光标对象留一份静态引用：只靠 ProtectedCursor 持有时，GC 时机不归我们管。</summary>
    private static readonly InputSystemCursor? HandCursor = CreateHandCursor();

    public HandCursorButton()
    {
        if (HandCursor is not null)
        {
            ProtectedCursor = HandCursor;
        }
    }

    /// <summary>
    /// Skia 档（Uno）上这枚光标可能没有实现：拿不到就当没有，按钮其余行为一模一样。
    /// 不抛出去是有意的——为一个光标把整张评论卡带崩不值得。
    /// </summary>
    private static InputSystemCursor? CreateHandCursor()
    {
        try
        {
            return InputSystemCursor.Create(InputSystemCursorShape.Hand);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
