using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace WinDouYin.Controls;

/// <summary>
/// 六格短信验证码输入：只收数字，输入后自动跳下一格，退格从空格回到上一格；
/// 粘贴六位数字会一次铺开。每格是标准 WinUI3 TextBox，但把模板里的清除键藏掉。
/// </summary>
public sealed partial class VerificationCodeBox : UserControl
{
    public static readonly DependencyProperty CodeProperty = DependencyProperty.Register(
        nameof(Code), typeof(string), typeof(VerificationCodeBox),
        new PropertyMetadata(string.Empty, OnCodeChanged));

    public static readonly DependencyProperty IsErrorProperty = DependencyProperty.Register(
        nameof(IsError), typeof(bool), typeof(VerificationCodeBox),
        new PropertyMetadata(false, OnIsErrorChanged));

    private readonly TextBox[] _digits;
    private bool _updating;

    public VerificationCodeBox()
    {
        InitializeComponent();
        _digits = [Digit0, Digit1, Digit2, Digit3, Digit4, Digit5];
    }

    public string Code
    {
        get => (string)GetValue(CodeProperty);
        set => SetValue(CodeProperty, value);
    }

    /// <summary>服务端退回验证码：六格数字和描边一起转成警示色；用户改任一格后由宿主清掉。</summary>
    public bool IsError
    {
        get => (bool)GetValue(IsErrorProperty);
        set => SetValue(IsErrorProperty, value);
    }

    /// <summary>验证码阶段出现时由宿主调用，把焦点放到第一个空格。</summary>
    public void FocusFirst()
    {
        int index = Array.FindIndex(_digits, static d => d.Text.Length == 0);
        _digits[index < 0 ? 0 : index].Focus(FocusState.Programmatic);
    }

    private static void OnCodeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not VerificationCodeBox box || box._updating)
        {
            return;
        }

        string code = e.NewValue as string ?? string.Empty;
        box._updating = true;
        try
        {
            for (int i = 0; i < box._digits.Length; i++)
            {
                box._digits[i].Text = i < code.Length ? code[i].ToString() : string.Empty;
            }
        }
        finally
        {
            box._updating = false;
        }
    }

    private static void OnIsErrorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VerificationCodeBox box)
        {
            box.ApplyErrorState();
        }
    }

    private void ApplyErrorState()
    {
        Brush? error = IsError ? Res("SystemFillColorCriticalBrush") as Brush : null;
        foreach (TextBox digit in _digits)
        {
            if (error is not null)
            {
                digit.Foreground = error;
                digit.BorderBrush = error;
            }
            else
            {
                // 回到样式里定义的 TextControlForeground / TextControlBorderBrush，不写死颜色。
                digit.ClearValue(Control.ForegroundProperty);
                digit.ClearValue(Control.BorderBrushProperty);
            }
        }
    }

    private static object? Res(string key) =>
        Application.Current.Resources.TryGetValue(key, out object? value) ? value : null;

    private void OnBeforeTextChanging(TextBox sender, TextBoxBeforeTextChangingEventArgs args)
    {
        if (_updating)
        {
            return;
        }

        string digits = new(args.NewText.Where(static c => char.IsAsciiDigit(c)).ToArray());
        if (digits.Length == args.NewText.Length && digits.Length <= 1)
        {
            return;
        }

        args.Cancel = true;
        if (digits.Length == 0)
        {
            sender.Text = string.Empty;
            SyncCode();
            return;
        }

        Distribute(digits, Array.IndexOf(_digits, sender));
    }

    private void OnDigitTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updating)
        {
            return;
        }

        var box = (TextBox)sender;
        string digits = new(box.Text.Where(static c => char.IsAsciiDigit(c)).ToArray());
        if (!string.Equals(box.Text, digits, StringComparison.Ordinal))
        {
            _updating = true;
            box.Text = digits;
            _updating = false;
            return;
        }

        SyncCode();
        int index = Array.IndexOf(_digits, box);
        if (digits.Length == 1 && index >= 0 && index < _digits.Length - 1)
        {
            _digits[index + 1].Focus(FocusState.Programmatic);
        }

        box.DispatcherQueue.TryEnqueue(() => HideDeleteButton(box));
    }

    private void OnDigitKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_updating)
        {
            return;
        }

        var box = (TextBox)sender;
        int index = Array.IndexOf(_digits, box);
        if (index < 0)
        {
            return;
        }

        if (e.Key == VirtualKey.Left && index > 0)
        {
            _digits[index - 1].Focus(FocusState.Programmatic);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Right && index < _digits.Length - 1)
        {
            _digits[index + 1].Focus(FocusState.Programmatic);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Back && box.Text.Length == 0 && index > 0)
        {
            _updating = true;
            _digits[index - 1].Text = string.Empty;
            _updating = false;
            SyncCode();
            _digits[index - 1].Focus(FocusState.Programmatic);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Delete)
        {
            _updating = true;
            box.Text = string.Empty;
            _updating = false;
            SyncCode();
            e.Handled = true;
        }
    }

    private void OnDigitGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
        {
            box.SelectAll();
            HideDeleteButton(box);
        }
    }

    /// <summary>粘贴六位码：一次铺开，不要求用户逐格点。</summary>
    private async void OnDigitPaste(object sender, TextControlPasteEventArgs e)
    {
        e.Handled = true;
        try
        {
            DataPackageView data = Clipboard.GetContent();
            if (!data.Contains(StandardDataFormats.Text))
            {
                return;
            }

            string text = await data.GetTextAsync();
            string digits = new(text.Where(static c => char.IsAsciiDigit(c)).ToArray());
            if (digits.Length > 0 && sender is TextBox box)
            {
                Distribute(digits, Array.IndexOf(_digits, box));
            }
        }
        catch
        {
            // 剪贴板读不到就当这次粘贴没发生
        }
    }

    private void OnDigitLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
        {
            box.DispatcherQueue.TryEnqueue(() => HideDeleteButton(box));
        }

        ApplyErrorState();
    }

    private void Distribute(string digits, int start)
    {
        if (start < 0)
        {
            start = 0;
        }

        _updating = true;
        try
        {
            int target = start;
            foreach (char c in digits)
            {
                if (target >= _digits.Length)
                {
                    break;
                }

                _digits[target].Text = c.ToString();
                target++;
            }
        }
        finally
        {
            _updating = false;
        }

        SyncCode();
        _digits[Math.Min(start + digits.Length, _digits.Length - 1)].Focus(FocusState.Programmatic);
    }

    private void SyncCode()
    {
        string code = string.Concat(_digits.Select(static d => d.Text));
        _updating = true;
        try
        {
            SetValue(CodeProperty, code);
        }
        finally
        {
            _updating = false;
        }
    }

    /// <summary>TextBox 模板里的 DeleteButton（那枚 ×）用属性关不掉，改成模板落地后从可视树里藏起来。</summary>
    private static void HideDeleteButton(DependencyObject root)
    {
        try
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is FrameworkElement { Name: "DeleteButton" } button)
                {
                    button.Visibility = Visibility.Collapsed;
                    button.Opacity = 0;
                    button.IsHitTestVisible = false;
                    return;
                }

                HideDeleteButton(child);
            }
        }
        catch
        {
            // 模板还没落地：下一个 TextChanged/GotFocus 再试一次
        }
    }
}
