using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using WinDouYin.Contracts;
using WinDouYin.Service;

namespace WinDouYin.Views;

/// <summary>
/// 接入记录的三级页：这一条接入的令牌状态 + 做了哪些分组（一组账号 + 一组能力）。
/// 导航参数是列表那一行本身（<see cref="McpAccessRow"/>），所以这里改完，回列表那一格的字立刻跟着变。
///
/// 策略在机器级目录、只有管理员能写：这里的每一次勾选/加号/删组只标记"有未保存的更改"，
/// 点「保存」才经 UAC 拉起管理员 CLI 写入。批准、重新生成令牌、撤销令牌也走同一条提权路径。
/// </summary>
public sealed partial class SettingsMcpAccessPage : Page
{
    public ObservableCollection<McpGroupCard> Groups { get; } = [];

    /// <summary>新建分组弹窗里那一列候选账号。</summary>
    public ObservableCollection<McpAccountChoice> Picks { get; } = [];

    private McpAccessRow? _row;
    private McpPolicyClient? _client;
    private int _revision;
    private IReadOnlyList<SavedAccountInfo> _saved = [];

    /// <summary>弹窗当前在编辑哪个分组的成员；null＝新建分组。</summary>
    private McpGroupCard? _editCard;

    /// <summary>绑定源铺好之前不许改状态：ItemsSource 重设那一拍控件也可能报一次 Click。</summary>
    private bool _ready;

    /// <summary>有未保存的分组/权限改动。</summary>
    private bool _dirty;

    /// <summary>提权命令在跑：按钮先禁用，避免连点弹两次 UAC。</summary>
    private bool _busy;

    public SettingsMcpAccessPage()
    {
        InitializeComponent();
        DataContext = this;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        _ready = false;
        _row = e.Parameter as McpAccessRow;
        _saved = LoadAccounts();
        _dirty = false;
        _busy = false;
        Picks.Clear();
        Groups.Clear();
        ErrorLine.Visibility = Visibility.Collapsed;
        AdminLine.Visibility = Visibility.Collapsed;

        if (_row is null)
        {
            // 列表那一行已经不在了（在别的窗口里被移除）：这页只剩一句实话，不给一个能点的空表。
            ClientLine.Text = Strings.Get("Settings_McpCapGone");
            TokenCard.Visibility = Visibility.Collapsed;
            PendingHint.Visibility = Visibility.Collapsed;
            GroupsSection.Visibility = Visibility.Collapsed;
            AddGroupButton.Visibility = Visibility.Collapsed;
            SaveBar.Visibility = Visibility.Collapsed;
            _ready = true;
            return;
        }

        ClientLine.Text = _row.Title;
        ReloadPolicy(expandFirst: true);
        _ready = true;
    }

    private async void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        if (_dirty)
        {
            ContentDialog dialog = new()
            {
                Title = Strings.Get("Settings_McpLeaveTitle"),
                Content = Strings.Get("Settings_McpLeaveBody"),
                PrimaryButtonText = Strings.Get("Settings_McpLeaveSave"),
                SecondaryButtonText = Strings.Get("Settings_McpLeaveDiscard"),
                CloseButtonText = Strings.Get("Settings_McpLeaveStay"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot,
            };

            ContentDialogResult choice = await dialog.ShowAsync();
            if (choice == ContentDialogResult.Primary)
            {
                await SaveAsync(goBack: true);
                return;
            }

            if (choice == ContentDialogResult.Secondary)
            {
                _dirty = false;
                Frame?.GoBack();
            }

            return;
        }

        Frame?.GoBack();
    }

    /// <summary>一项能力被勾/取消：以勾选框自己的状态为准（三态没开，null 当没勾），只标记未保存。</summary>
    private void Capability_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready
            || sender is not CheckBox { Tag: McpPermissionOption option, IsChecked: var state }
            || FindCard(option) is not { } card)
        {
            return;
        }

        option.IsChecked = state == true;
        card.RefreshSummary();
        MarkDirty();
    }

    /// <summary>一组的数据边界总闸被勾/取消：只改内存，保存时随分组一起走 UAC。
    /// 关掉总闸不动组内那些能力的勾选——再打开时原来勾着的还在。</summary>
    private void Boundary_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not CheckBox { Tag: McpBoundarySection section, IsChecked: var state })
        {
            return;
        }

        section.IsChecked = state == true;
        MarkDirty();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not Button { Tag: McpGroupCard card })
        {
            return;
        }

        foreach (McpPermissionOption option in card.Options)
        {
            option.IsChecked = true;
        }

        card.RefreshSummary();
        MarkDirty();
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not Button { Tag: McpGroupCard card })
        {
            return;
        }

        foreach (McpPermissionOption option in card.Options)
        {
            option.IsChecked = false;
        }

        card.RefreshSummary();
        MarkDirty();
    }

    private void DeleteGroup_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not Button { Tag: McpGroupCard card })
        {
            return;
        }

        Groups.Remove(card);
        UpdateGroupsEmpty();
        MarkDirty();
    }

    /// <summary>编辑按钮：复用新建分组那套账号面板，勾选＝留在这一组，取消＝移出。已被别组占住的号不可点。</summary>
    private void EditAccounts_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || sender is not Button { Tag: McpGroupCard card })
        {
            return;
        }

        _editCard = card;
        FillPicks(card);
        GroupNameBox.Visibility = Visibility.Collapsed;
        GroupDialog.Title = string.Format(Strings.Get("Settings_McpGroupEditDialog/Title"), card.Name);
        GroupDialog.PrimaryButtonText = Strings.Get("Settings_McpGroupEditDialog/PrimaryButtonText");
        GroupDialog.XamlRoot = XamlRoot;
        // 对话框不跟主窗运行期主题翻：显示前刷一次（Uno 的 ContentDialog 没有 Opening 事件，走不了 XAML 那条钩子）
        GroupDialog.RequestedTheme = App.GetPopupTheme();
        _ = GroupDialog.ShowAsync();
    }

    private void AddGroup_Click(object sender, RoutedEventArgs e)
    {
        if (!_ready || _client is null)
        {
            return;
        }

        _editCard = null;
        FillPicks(null);
        GroupNameBox.Visibility = Visibility.Visible;
        GroupNameBox.Text = string.Format(Strings.Get("Settings_McpGroupDefaultName"), Groups.Count + 1);
        GroupDialog.Title = Strings.Get("Settings_McpGroupAddDialog/Title");
        GroupDialog.PrimaryButtonText = Strings.Get("Settings_McpGroupAddDialog/PrimaryButtonText");
        GroupDialog.XamlRoot = XamlRoot;
        // 对话框不跟主窗运行期主题翻：显示前刷一次（Uno 的 ContentDialog 没有 Opening 事件，走不了 XAML 那条钩子）
        GroupDialog.RequestedTheme = App.GetPopupTheme();
        _ = GroupDialog.ShowAsync();
    }

    /// <summary>把本机账号铺进候选列表；编辑某个组时，该组成员预先勾上且不算被别组占住。</summary>
    private void FillPicks(McpGroupCard? edit)
    {
        Picks.Clear();
        HashSet<string> listed = new(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<McpAccessGroup> all = Snapshot();
        foreach (SavedAccountInfo account in _saved)
        {
            bool mine = edit is not null &&
                edit.AccountUids.Contains(account.Uid, StringComparer.OrdinalIgnoreCase);
            string owner = McpAccessStore.GroupOf(all, account.Uid);

            Picks.Add(new McpAccountChoice(
                account.Uid,
                McpAccounts.DisplayOf(account),
                account.AvatarUrl,
                mine ? string.Empty : owner)
            {
                IsChecked = mine,
            });
            listed.Add(account.Uid);
        }

        // 组里可能还留着本机已退登的号：档案里没有了，也要列出来，否则一确认就被默默踢掉。
        if (edit is not null)
        {
            foreach (string uid in edit.AccountUids)
            {
                if (!listed.Contains(uid))
                {
                    Picks.Add(new McpAccountChoice(uid, uid, string.Empty, string.Empty)
                    {
                        IsChecked = true,
                    });
                }
            }
        }

        _ = McpAccounts.LoadAvatarsAsync(Picks);
        NoAccountsLine.Visibility = Picks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AddGroupError.Visibility = Visibility.Collapsed;
    }

    private void GroupDialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args) => _editCard = null;

    /// <summary>弹窗主按钮：编辑模式只改成员；新建模式还要校验名字、重名与至少一个账号。</summary>
    private void GroupDialog_Primary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        IReadOnlyList<string> accounts = [.. Picks.Where(static p => p.IsChecked && p.IsPickable).Select(static p => p.Uid)];

        if (_editCard is not null)
        {
            _editCard.Accounts.Clear();
            foreach (string uid in accounts)
            {
                _editCard.Accounts.Add(new McpAccountAvatar(uid, uid, string.Empty));
            }

            _editCard.FillAccounts(_saved);
            MarkDirty();
            return;
        }

        string name = GroupNameBox.Text.Trim();
        string error = name.Length == 0
            ? Strings.Get("Settings_McpGroupNameRequired")
            : Groups.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase))
                ? Strings.Get("Settings_McpGroupNameTaken")
                : accounts.Count == 0
                    ? Strings.Get("Settings_McpGroupAccountRequired")
                    : string.Empty;

        if (error.Length > 0)
        {
            args.Cancel = true;
            AddGroupError.Text = error;
            AddGroupError.Visibility = Visibility.Visible;
            return;
        }

        McpGroupCard card = new(
            name, accounts, McpCapabilities.DefaultCapabilities, McpBoundaries.DefaultScopes)
        {
            IsExpanded = true,
        };
        card.FillAccounts(_saved);
        Groups.Add(card);
        UpdateGroupsEmpty();
        MarkDirty();
    }

    private async void Save_Click(object sender, RoutedEventArgs e) => await SaveAsync(goBack: false);

    private void Discard_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _client is null)
        {
            return;
        }

        _dirty = false;
        ReloadPolicy(expandFirst: false);
        ShowInfo(Strings.Get("Settings_McpDiscarded"));
    }

    private async void Approve_Click(object sender, RoutedEventArgs e) => await EnrollAsync(rotate: false);

    private async void Regenerate_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _row is null)
        {
            return;
        }

        bool confirmed = await ConfirmAsync(
            Strings.Get("Settings_McpRegenerateTitle"),
            Strings.Get("Settings_McpRegenerateBody"),
            Strings.Get("Settings_McpRegeneratePrimary"));
        if (confirmed)
        {
            await EnrollAsync(rotate: true);
        }
    }

    private async void Revoke_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _row is null)
        {
            return;
        }

        bool confirmed = await ConfirmAsync(
            Strings.Get("Settings_McpRevokeTitle"),
            Strings.Get("Settings_McpRevokeBody"),
            Strings.Get("Settings_McpRevokePrimary"));
        if (!confirmed)
        {
            return;
        }

        _busy = true;
        SetActionsEnabled(false);
        UpdateSaveBar();
        McpAdminResult result = await McpAdminClient.RevokeAsync(_row.Key);
        _busy = false;
        SetActionsEnabled(true);

        if (!result.Ok)
        {
            ShowFailure(result);
            UpdateSaveBar();
            return;
        }

        RefreshClientState();
        ShowInfo(Strings.Get("Settings_McpRevokeDone"));
    }

    private void CopyConfig_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _row is null)
        {
            return;
        }

        string? config = McpAdminClient.ReadClientConfig(_row.Key);
        if (string.IsNullOrWhiteSpace(config))
        {
            ShowError(Strings.Get("Settings_McpCopyConfigMissing"));
            return;
        }

        ShowInfo(CopyText(config)
            ? Strings.Get("Settings_McpConfigCopied")
            : Strings.Get("Settings_McpConfigCopyFailed"));
    }

    /// <summary>批准 / 重新生成：两者都是 enroll，区别只在策略里已有令牌时要不要 --rotate。</summary>
    private async Task EnrollAsync(bool rotate)
    {
        if (_busy || _row is null)
        {
            return;
        }

        _busy = true;
        SetActionsEnabled(false);
        UpdateSaveBar();
        McpAdminResult result = await McpAdminClient.EnrollAsync(_row.Key, rotate);
        _busy = false;
        SetActionsEnabled(true);

        if (!result.Ok)
        {
            ShowFailure(result);
            UpdateSaveBar();
            return;
        }

        RefreshClientState();

        string? config = McpAdminClient.ReadClientConfig(_row.Key);
        if (string.IsNullOrWhiteSpace(config))
        {
            ShowError(Strings.Get("Settings_McpCopyConfigMissing"));
            return;
        }

        await ShowConfigDialogAsync(config);
    }

    private async Task SaveAsync(bool goBack)
    {
        if (_busy || _row is null || _client is null)
        {
            return;
        }

        _busy = true;
        SetActionsEnabled(false);
        UpdateSaveBar();
        ErrorLine.Visibility = Visibility.Collapsed;
        AdminLine.Visibility = Visibility.Collapsed;

        McpAdminResult result = await McpAdminClient.ApplyAsync(_row.Key, _revision, Snapshot());
        _busy = false;
        SetActionsEnabled(true);

        if (result.Ok)
        {
            _dirty = false;
            ReloadPolicy(expandFirst: false);
            string detail = Summarize(result.Message);
            ShowInfo(detail.Length > 0 ? detail : Strings.Get("Settings_McpSavedGeneric"));
            if (goBack)
            {
                Frame?.GoBack();
            }

            return;
        }

        if (result.Outcome == McpAdminOutcome.Conflict)
        {
            // 只刷新策略状态与修订号：用户刚摆的分组留在页面上，再点一次保存即可。
            RefreshClientState();
            ShowError(Strings.Get("Settings_McpSaveConflict"));
            UpdateSaveBar();
            return;
        }

        ShowFailure(result);
        UpdateSaveBar();
    }

    /// <summary>取消管理员授权不算错误：用次要色的说明行，别在错误行里报红。</summary>
    private void ShowFailure(McpAdminResult result)
    {
        if (result.Outcome == McpAdminOutcome.Canceled)
        {
            ShowInfo(DescribeFailure(result));
            return;
        }

        ShowError(DescribeFailure(result));
    }

    /// <summary>从盘上重读这一条接入，重铺状态卡与卡片；展开状态按组名保留（首次进入展开第一组）。</summary>
    private void ReloadPolicy(bool expandFirst)
    {
        HashSet<string> expanded = [.. Groups.Where(static g => g.IsExpanded).Select(static g => g.Name)];

        RefreshClientState();

        Groups.Clear();
        if (_client is not null)
        {
            foreach (McpAccessGroup group in _client.Groups)
            {
                McpGroupCard card = new(group.Name, group.Accounts, group.Capabilities, group.Scopes)
                {
                    IsExpanded = expandFirst ? Groups.Count == 0 : expanded.Contains(group.Name),
                };
                card.FillAccounts(_saved);
                Groups.Add(card);
            }
        }

        UpdateGroupsVisibility();
    }

    /// <summary>只刷新令牌状态与修订号，不碰页面上未保存的分组（批准/撤销后走这条）。</summary>
    private void RefreshClientState()
    {
        McpPolicySnapshot policy = McpAccessStore.LoadPolicy();
        _revision = policy.Revision;
        _client = _row is null
            ? null
            : policy.Clients.FirstOrDefault(c => string.Equals(c.Key, _row.Key, StringComparison.Ordinal));

        // 先刷列表那一行，状态卡上的令牌指纹/授权时间才拿得到新值。
        RefreshRowLink(policy);
        UpdateStatus(policy);
        UpdateGroupsVisibility();
        UpdateSaveBar();
    }

    /// <summary>把列表那一行也刷一遍（同一个对象，回去立刻看到新状态）。</summary>
    private void RefreshRowLink(McpPolicySnapshot policy)
    {
        if (_row is null)
        {
            return;
        }

        McpAccessEntry? entry = McpAccessStore.LoadRows(policy)
            .FirstOrDefault(r => string.Equals(r.Key, _row.Key, StringComparison.Ordinal));
        if (entry is not null)
        {
            _row.Refresh(entry);
            _row.RebuildAccounts(_saved);
        }
    }

    private void UpdateStatus(McpPolicySnapshot policy)
    {
        if (_row is null)
        {
            return;
        }

        TokenCard.Visibility = Visibility.Visible;
        TokenFingerprintLine.Visibility = Visibility.Collapsed;
        SourceLine.Visibility = Visibility.Collapsed;
        PendingHint.Visibility = Visibility.Collapsed;

        bool missing = !policy.Exists;
        bool broken = policy.Exists && policy.Error.Length > 0;

        if (missing || broken)
        {
            TokenIcon.Glyph = "\uE7BA";
            TokenStatusTitle.Text = missing
                ? Strings.Get("Settings_McpPolicyMissingTitle")
                : Strings.Get("Settings_McpPolicyBrokenTitle");
            TokenStatusDetail.Text = missing
                ? Strings.Get("Settings_McpPolicyMissingDetail")
                : string.Format(Strings.Get("Settings_McpPolicyBrokenText"), policy.Error);
            SetActions(approve: false, copy: false, regenerate: false, revoke: false);
            return;
        }

        if (_client is null)
        {
            TokenIcon.Glyph = "\uE7BA";
            TokenStatusTitle.Text = Strings.Get("Settings_McpStatePending");
            TokenStatusDetail.Text = Strings.Get("Settings_McpStatePendingDetail");
            TokenFingerprintLine.Text = string.Format(Strings.Get("Settings_McpAccessKey"), _row.Key);
            TokenFingerprintLine.Visibility = Visibility.Visible;
            if (_row.SourceText.Length > 0)
            {
                SourceLine.Text = string.Format(Strings.Get("Settings_McpSource"), _row.SourceText);
                SourceLine.Visibility = Visibility.Visible;
            }

            SetActions(approve: true, copy: false, regenerate: false, revoke: false);
            PendingHint.Visibility = Visibility.Visible;
            return;
        }

        TokenFingerprintLine.Text = Strings.Get("Settings_McpUacHint");
        TokenFingerprintLine.Visibility = Visibility.Visible;

        if (_client.TokenHash.Length == 0)
        {
            TokenIcon.Glyph = "\uE72E";
            TokenStatusTitle.Text = Strings.Get("Settings_McpStateRevoked");
            TokenStatusDetail.Text = Strings.Get("Settings_McpStateNoTokenDetail");
            SetActions(approve: true, copy: false, regenerate: false, revoke: false);
            return;
        }

        TokenIcon.Glyph = "\uE73E";
        TokenStatusTitle.Text = Strings.Get("Settings_McpStateApproved");
        TokenStatusDetail.Text = string.Format(
            Strings.Get("Settings_McpStateApprovedDetail"),
            _row.TokenFingerprint,
            FormatDate(_client.ApprovedUnix));
        SetActions(
            approve: false,
            copy: McpAdminClient.HasClientConfig(_row.Key),
            regenerate: true,
            revoke: true);
    }

    private void SetActions(bool approve, bool copy, bool regenerate, bool revoke)
    {
        ApproveButton.Visibility = approve ? Visibility.Visible : Visibility.Collapsed;
        CopyConfigButton.Visibility = copy ? Visibility.Visible : Visibility.Collapsed;
        RegenerateButton.Visibility = regenerate ? Visibility.Visible : Visibility.Collapsed;
        RevokeButton.Visibility = revoke ? Visibility.Visible : Visibility.Collapsed;
        SetActionsEnabled(!_busy);
    }

    private void SetActionsEnabled(bool enabled)
    {
        ApproveButton.IsEnabled = enabled;
        CopyConfigButton.IsEnabled = enabled;
        RegenerateButton.IsEnabled = enabled;
        RevokeButton.IsEnabled = enabled;
        AddGroupButton.IsEnabled = enabled && _client is not null;
    }

    private void UpdateGroupsVisibility()
    {
        bool canManage = _client is not null;
        GroupsSection.Visibility = canManage ? Visibility.Visible : Visibility.Collapsed;
        AddGroupButton.Visibility = canManage ? Visibility.Visible : Visibility.Collapsed;
        UpdateGroupsEmpty();
    }

    private void UpdateGroupsEmpty()
    {
        GroupsEmpty.Visibility = _client is not null && Groups.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateSaveBar()
    {
        if (_client is null)
        {
            SaveBar.Visibility = Visibility.Collapsed;
            return;
        }

        SaveBar.Visibility = Visibility.Visible;
        SaveState.Text = _busy
            ? Strings.Get("Settings_McpSaving")
            : _dirty
                ? Strings.Get("Settings_McpUnsaved")
                : Strings.Get("Settings_McpNoChanges");
        SaveButton.IsEnabled = _dirty && !_busy;
        DiscardButton.IsEnabled = _dirty && !_busy;
    }

    private void MarkDirty()
    {
        if (!_ready || _client is null)
        {
            return;
        }

        _dirty = true;
        UpdateSaveBar();
    }

    private async Task<bool> ConfirmAsync(string title, string body, string primary)
    {
        ContentDialog dialog = new()
        {
            Title = title,
            Content = body,
            PrimaryButtonText = primary,
            CloseButtonText = Strings.Get("Settings_McpCancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    /// <summary>把刚发放的配置摆出来：只读文本框 + 一键复制。关闭后令牌只留在本机文件里。</summary>
    private async Task ShowConfigDialogAsync(string config)
    {
        // AcceptsReturn 必须早于 Text：单行态下赋进去的多行文本会被砍到第一行，界面上就只剩一个 "{"。
        TextBox box = new()
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"),
            MinHeight = 180,
            MaxHeight = 320,
        };
        box.Text = config;

        ContentDialog dialog = new()
        {
            Title = Strings.Get("Settings_McpConfigDialogTitle"),
            Content = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock
                    {
                        Text = Strings.Get("Settings_McpConfigDialogBody"),
                        TextWrapping = TextWrapping.Wrap,
                    },
                    box,
                },
            },
            PrimaryButtonText = Strings.Get("Settings_McpConfigDialogCopy"),
            CloseButtonText = Strings.Get("Settings_McpCancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        bool copied = false;
        bool failed = false;
        dialog.PrimaryButtonClick += (_, _) =>
        {
            copied = CopyText(config);
            failed = !copied;
        };

        await dialog.ShowAsync();

        if (copied)
        {
            ShowInfo(Strings.Get("Settings_McpConfigCopied"));
        }
        else if (failed)
        {
            ShowError(Strings.Get("Settings_McpConfigCopyFailed"));
        }
    }

    private static bool CopyText(string text)
    {
        try
        {
            DataPackage package = new();
            package.SetText(text);
            Clipboard.SetContent(package);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private string DescribeFailure(McpAdminResult result)
    {
        string detail = Summarize(result.Message);
        return result.Outcome switch
        {
            McpAdminOutcome.Canceled => Strings.Get("Settings_McpAdminCanceled"),
            McpAdminOutcome.Conflict => Strings.Get("Settings_McpSaveConflict"),
            McpAdminOutcome.ElevationRequired => Strings.Get("Settings_McpAdminDenied"),
            McpAdminOutcome.Unsupported => Strings.Get("Settings_McpAdminUnsupported"),
            _ => detail.Length > 0
                ? string.Format(Strings.Get("Settings_McpAdminFailed"), result.ExitCode, detail)
                : string.Format(Strings.Get("Settings_McpAdminFailedNoDetail"), result.ExitCode),
        };
    }

    private static string Summarize(string message)
    {
        string flat = message.Trim().Replace("\r\n", "\n").Replace('\n', '；');
        return flat.Length <= 400 ? flat : flat[..400] + "…";
    }

    private static string FormatDate(long unix) => unix <= 0
        ? Strings.Get("Settings_McpSeenNever")
        : DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    private void ShowInfo(string text)
    {
        AdminLine.Text = text;
        AdminLine.Visibility = Visibility.Visible;
        ErrorLine.Visibility = Visibility.Collapsed;
    }

    private void ShowError(string text)
    {
        ErrorLine.Text = text;
        ErrorLine.Visibility = Visibility.Visible;
        AdminLine.Visibility = Visibility.Collapsed;
    }

    /// <summary>把页面上这几张卡折成账本那一份（写盘与"这个号被谁占了"都看它）。</summary>
    private IReadOnlyList<McpAccessGroup> Snapshot() =>
        [.. Groups.Select(static g => new McpAccessGroup(
            g.Name, g.AccountUids, g.Granted, g.GrantedScopes))];

    private McpGroupCard? FindCard(McpPermissionOption option) =>
        Groups.FirstOrDefault(g => g.Options.Contains(option));

    /// <summary>本机登过的号；取数层没挂上或没档时给空。</summary>
    private static IReadOnlyList<SavedAccountInfo> LoadAccounts()
    {
        try
        {
            return Douyin.Attached ? Douyin.Feed.RecentSavedAccounts() : [];
        }
        catch
        {
            return [];
        }
    }
}
