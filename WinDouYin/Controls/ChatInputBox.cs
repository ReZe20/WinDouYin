using Microsoft.UI.Xaml.Controls;

namespace WinDouYin.Controls;

/// <summary>
/// 聊天输入框的影子控件，只有 Skia 档在编。Uno 的 RichEditBox 只有形状没有肉：
/// <c>Document</c> 取值当场抛、<c>TextChanged</c> 挂上去是空转（运行时程序集元数据实测），
/// 所以那一档换成 TextBox，表情退化成官方码文本。
/// Windows 档不编这枚类：共享 XAML 直接摆系统 RichEditBox——托管子类顶在那里，
/// 进聊天视图首用就裸抛"不支持此接口"（0x80004001 QI 失败），与 TitleBar/Layout 两发同族。
/// </summary>
#if HAS_UNO
public class ChatInputBox : TextBox
{
}
#endif
