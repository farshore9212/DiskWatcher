using System.Reflection;

namespace DiskWatcher.App.Infrastructure;

internal static class AppVersion
{
    /// <summary>版本号之后附上源码提交的前 7 位，反馈问题时能准确对应到代码。</summary>
    public static string Current { get; } = Read();

    private static string Read()
    {
        var assembly = Assembly.GetExecutingAssembly();
        string? version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        int separator = version?.IndexOf('+', StringComparison.Ordinal) ?? -1;
        return version is not null && separator > 0 && version.Length >= separator + 8
            ? $"{version[..separator]}（{version.Substring(separator + 1, 7)}）"
            : version ?? assembly.GetName().Version?.ToString(3) ?? "未知";
    }
}
