using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Filtering;

/// <summary>
/// 将 Windows NT 内核设备路径（例如 \Device\HarddiskVolume3\foo.txt）转换为 DOS 盘符路径（D:\foo.txt）。
/// 按设备路径长度降序匹配并验证分隔符边界，避免 HarddiskVolume1 误匹配 HarddiskVolume10。
/// </summary>
public sealed class NtPathTranslator
{
    private readonly (string NtPrefix, string DriveLetter, VolumeInfo Volume)[] _mappings;

    public NtPathTranslator(IEnumerable<VolumeInfo> volumes)
    {
        ArgumentNullException.ThrowIfNull(volumes);

        _mappings = volumes
            .Where(v => !string.IsNullOrWhiteSpace(v.NtDevicePath))
            .Select(v => (
                NtPrefix: v.NtDevicePath.TrimEnd('\\'),
                DriveLetter: v.DriveLetter.TrimEnd('\\'),
                Volume: v))
            .OrderByDescending(x => x.NtPrefix.Length)
            .ToArray();
    }

    /// <summary>
    /// 尝试根据 NT 设备路径或 DOS 盘符前缀查找对应的逻辑卷。
    /// </summary>
    public bool TryMatchVolume(string? rawPath, out VolumeInfo? volume, out string translatedPath)
    {
        volume = null;
        translatedPath = rawPath ?? string.Empty;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        // 1. 先检查是否为 NT 设备路径（\Device\HarddiskVolumeX...）
        foreach (var (ntPrefix, driveLetter, vol) in _mappings)
        {
            if (!rawPath.StartsWith(ntPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (rawPath.Length == ntPrefix.Length)
            {
                volume = vol;
                translatedPath = string.IsNullOrEmpty(driveLetter) ? rawPath : $"{driveLetter}\\";
                return true;
            }

            if (rawPath[ntPrefix.Length] == '\\')
            {
                volume = vol;
                translatedPath = string.IsNullOrEmpty(driveLetter)
                    ? rawPath
                    : string.Concat(driveLetter, rawPath.AsSpan(ntPrefix.Length));
                return true;
            }
        }

        // 2. 再检查是否已经是 DOS 盘符路径（如 D:\...）
        if (rawPath.Length >= 2 && rawPath[1] == ':')
        {
            var prefix = rawPath[..2];
            foreach (var (_, driveLetter, vol) in _mappings)
            {
                if (!string.IsNullOrEmpty(driveLetter) &&
                    string.Equals(driveLetter, prefix, StringComparison.OrdinalIgnoreCase))
                {
                    volume = vol;
                    translatedPath = rawPath;
                    return true;
                }
            }
        }

        return false;
    }

    public string Translate(string? rawPath, string? fallbackDriveLetter = null)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        if (TryMatchVolume(rawPath, out _, out var translated))
        {
            return translated;
        }

        // ETW FileIO 事件常返回卷相对路径（如 \Users\foo\bar.dat），结合区段解析出的盘符补全为 D:\Users\foo\bar.dat
        if (!string.IsNullOrWhiteSpace(fallbackDriveLetter) &&
            rawPath.StartsWith('\\') &&
            !rawPath.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) &&
            !rawPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return string.Concat(fallbackDriveLetter.TrimEnd('\\'), rawPath);
        }

        return rawPath;
    }
}
