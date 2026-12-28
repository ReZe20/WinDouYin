using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinDouYin.ViewModels;

namespace WinDouYin.Models;

/// <summary>向导「登录账号」页的插件行：不选中、可拖动排序；右侧「添加账号」按钮或已登录账号头像。</summary>
public sealed class LoginPluginItem : INotifyPropertyChanged
{
    private string _id = "";
    private string _name = "";
    private string _nickname = "";
    private ImageSource? _iconSource;
    private ImageSource? _avatar;
    private bool _isActive;
    private bool _isLoggedIn;
    private bool _hasIcon;
    private bool _isLoginExpanded;
    private object? _loginContent;

    public ObservableCollection<AccountRowViewModel> Accounts { get; } = [];

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id
    {
        get => _id;
        set
        {
            if (_id != value)
            {
                _id = value;
                Notify(nameof(Id));
            }
        }
    }

    public string Name
    {
        get => _name;
        set
        {
            if (_name != value)
            {
                _name = value;
                Notify(nameof(Name));
            }
        }
    }

    public string Nickname
    {
        get => _nickname;
        set
        {
            if (_nickname != value)
            {
                _nickname = value;
                Notify(nameof(Nickname));
            }
        }
    }

    public ImageSource? IconSource
    {
        get => _iconSource;
        set
        {
            if (!ReferenceEquals(_iconSource, value))
            {
                _iconSource = value;
                Notify(nameof(IconSource));
            }
        }
    }

    public bool HasIcon
    {
        get => _hasIcon;
        set
        {
            if (_hasIcon != value)
            {
                _hasIcon = value;
                Notify(nameof(HasIcon));
                Notify(nameof(IconVisibility));
                Notify(nameof(GlyphVisibility));
            }
        }
    }

    public Visibility IconVisibility => HasIcon ? Visibility.Visible : Visibility.Collapsed;

    public Visibility GlyphVisibility => HasIcon ? Visibility.Collapsed : Visibility.Visible;

    public ImageSource? Avatar
    {
        get => _avatar;
        set
        {
            if (!ReferenceEquals(_avatar, value))
            {
                _avatar = value;
                Notify(nameof(Avatar));
            }
        }
    }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive != value)
            {
                _isActive = value;
                Notify(nameof(IsActive));
            }
        }
    }

    public bool IsLoggedIn
    {
        get => _isLoggedIn;
        set
        {
            if (_isLoggedIn != value)
            {
                _isLoggedIn = value;
                Notify(nameof(IsLoggedIn));
                Notify(nameof(ButtonVisibility));
                Notify(nameof(AvatarVisibility));
                Notify(nameof(StateText));
            }
        }
    }

    public Visibility ButtonVisibility => IsLoggedIn ? Visibility.Collapsed : Visibility.Visible;

    public Visibility AvatarVisibility => IsLoggedIn ? Visibility.Visible : Visibility.Collapsed;

    public string StateText => IsLoggedIn ? "已登录" : "未登录";

    /// <summary>Expander 是否展开（点添加账号/加号时由 VM 打开）。</summary>
    public bool IsLoginExpanded
    {
        get => _isLoginExpanded;
        set
        {
            if (_isLoginExpanded != value)
            {
                _isLoginExpanded = value;
                Notify(nameof(IsLoginExpanded));
            }
        }
    }

    public Visibility AccountListVisibility => LoginContent is null && Accounts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility EmptyHintVisibility => LoginContent is null && Accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public void NotifyAccountsChanged()
    {
        Notify(nameof(AccountListVisibility));
        Notify(nameof(EmptyHintVisibility));
    }

    /// <summary>展开区里挂的登录面板（共享一个 LoginPanel 实例，谁在登录就挂到谁下面）。</summary>
    public object? LoginContent
    {
        get => _loginContent;
        set
        {
            if (!ReferenceEquals(_loginContent, value))
            {
                _loginContent = value;
                Notify(nameof(LoginContent));
                Notify(nameof(AccountListVisibility));
                Notify(nameof(EmptyHintVisibility));
            }
        }
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
