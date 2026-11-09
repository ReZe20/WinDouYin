#if !HAS_UNO
using Microsoft.Win32;
#endif

namespace WinDouYin.Service;

/// <summary>
/// 开机自启：未打包应用走 HKCU 的 Run 项（不碰需要包身份的 <c>StartupTask</c>）。
/// 命令行带 <c>--tray</c>——由 Run 拉起来的那一程只挂托盘、主窗不露脸；手动双击图标启动不带这个参数，照常开窗。
/// 状态以注册表为唯一事实源，不往 settings.json 里再存一份，避免两处打架。
/// Skia/Uno 档没有 Windows Run 项，整段退成空桩。
/// </summary>
public static class StartupRegistration
{
    /// <summary>Run 项里那个启动参数：自启实例据此缩到托盘。</summary>
    public const string TrayArgument = "--tray";

#if HAS_UNO

    public static bool IsEnabled() => false;

    public static bool SetEnabled(bool enabled) => false;

#else

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "WinDouYin";

    /// <summary>Run 项在不在、值是不是指向当前这份 exe（用户手改过路径时不认，按下一次写入自己纠正）。</summary>
    public static bool IsEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            string? value = key?.GetValue(ValueName) as string;
            return value is not null
                && value.StartsWith(CommandPrefix(), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            App.Log("autostart: 读 Run 项失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>写/删 Run 项；写完回读一次，失败（权限、策略、安全软件拦截）如实报给调用方让开关回弹。</summary>
    public static bool SetEnabled(bool enabled)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (key is null)
            {
                return false;
            }

            if (enabled)
            {
                key.SetValue(ValueName, CommandPrefix() + " " + TrayArgument, RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            bool ok = IsEnabled() == enabled;
            if (!ok)
            {
                App.Log("autostart: 回读不一致，写入可能被拦");
            }

            return ok;
        }
        catch (Exception ex)
        {
            App.Log("autostart: 写 Run 项失败：" + ex.Message);
            return false;
        }
    }

    private static string CommandPrefix() => "\"" + ExePath() + "\"";

    private static string ExePath() =>
        Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "WinDouYin.exe");

#endif
}
