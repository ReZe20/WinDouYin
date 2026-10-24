using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Controls;

/// <summary>
/// 聊天输入框的影子控件。Uno 的 RichEditBox 只有形状没有肉：<c>Document</c> 取值当场抛、
/// <c>TextChanged</c> 挂上去是空转（运行时程序集元数据实测），所以 Skia 档换成 TextBox，
/// 表情退化成官方码文本；Windows 档仍是系统 RichEditBox 本身，插图与透明标签那套一字未动。
/// </summary>
#if HAS_UNO
public class ChatInputBox : TextBox
#else
public class ChatInputBox : RichEditBox
#endif
{
}
