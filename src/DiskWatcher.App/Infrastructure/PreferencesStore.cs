using System.IO;
using System.Security;
using DiskWatcher.Presentation;
using Microsoft.Win32;

namespace DiskWatcher.App.Infrastructure;

/// <summary>
/// 界面偏好的持久化。写在 HKCU 而不是 %LOCALAPPDATA% 下的文件：本程序以管理员身份运行，
/// 向普通权限可写的目录写文件，可能被事先布置的链接引导去覆盖系统文件。
/// </summary>
internal static class PreferencesStore
{
    private const string KeyPath = @"Software\DiskWatcher";
    private const string ValueName = "UiPreferences";

    public static UiPreferences Load()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return UiPreferences.Parse(key?.GetValue(ValueName) as string);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return new UiPreferences();
        }
    }

    /// <summary>保存失败只意味着下次启动恢复默认外观，不值得在退出时打扰用户。</summary>
    public static void Save(UiPreferences preferences)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
            key.SetValue(ValueName, preferences.Serialize());
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // 有意忽略，见方法说明
        }
    }
}
