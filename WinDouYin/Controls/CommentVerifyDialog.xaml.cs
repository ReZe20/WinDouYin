using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinDouYin.Contracts;

namespace WinDouYin.Controls;

/// <summary>
/// 评论被要求短信身份验证时弹出的六格验证窗。协议层由构造注入，界面只驱动按钮与状态话；
/// 通过后 <see cref="Verified"/> 置真，宿主据此原样重发那条评论（凭证已由 CookieContainer 自动落地）。
/// </summary>
public sealed partial class CommentVerifyDialog : ContentDialog, INotifyPropertyChanged
{
    private readonly ICommentVerify _verify;
    private string _code = "";

    public CommentVerifyDialog(ICommentVerify verify, string decisionHeader)
    {
        _verify = verify;
        var detected = verify.Detect(decisionHeader);
        verify.Begin(detected);
        InitializeComponent();
        Apply(detected);
        SendCodeButton.IsEnabled = detected.CanSend;   // 显式点才发；无短信方式时保持禁用
    }

    /// <summary>凭证是否已落地、宿主可以重发评论。</summary>
    public bool Verified { get; private set; }

    /// <summary>六格验证码（x:Bind TwoWay 到 VerificationCodeBox.Code）。</summary>
    public string Code
    {
        get => _code;
        set
        {
            if (_code != value)
            {
                _code = value;
                OnPropertyChanged();
                SubmitButton.IsEnabled = value.Length == 6;
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private async void OnSendCode(object sender, RoutedEventArgs e)
    {
        SendCodeButton.IsEnabled = false;
        StatusText.Text = "正在发送短信…";
        try
        {
            var state = await _verify.SendCodeAsync(CancellationToken.None);
            Apply(state);
            if (state.Mobile.Length > 0)
            {
                MobileText.Text = "验证码将发往 " + state.Mobile;
                MobileText.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "发码失败：" + ex.Message;
            SendCodeButton.IsEnabled = true;
        }
    }

    private async void OnSubmit(object sender, RoutedEventArgs e)
    {
        if (Code.Length != 6)
        {
            return;
        }

        SubmitButton.IsEnabled = false;
        StatusText.Text = "正在校验…";
        try
        {
            var state = await _verify.ValidateCodeAsync(Code, CancellationToken.None);
            Apply(state);
            CodeBox.IsError = !state.Done;
            if (state.Done)
            {
                Verified = true;
                Hide();
            }
            else
            {
                SubmitButton.IsEnabled = Code.Length == 6;
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "校验失败：" + ex.Message;
            SubmitButton.IsEnabled = true;
        }
    }

    private void Apply(CommentVerifyState state)
    {
        PromptText.Text = state.Note;
        StatusText.Text = state.CanCode ? "收到六位码后填入并提交" : "";
        CodeBox.Visibility = state.CanCode ? Visibility.Visible : Visibility.Collapsed;
        SubmitButton.IsEnabled = state.CanCode && Code.Length == 6;
        if (state.CanCode)
        {
            CodeBox.FocusFirst();
        }
    }
}
