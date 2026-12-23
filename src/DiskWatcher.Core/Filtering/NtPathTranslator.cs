using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Filtering;

/// <summary>
/// 将 Windows NT 内核设备路径（例如 \Device\HarddiskVolume3\foo.txt）转换为 DOS 盘符或 NTFS 目录挂载点路径。
/// 按前缀长度降序匹配并验证分隔符边界，避免 HarddiskVolume1 误匹配 HarddiskVolume10 或 C:\ 误匹配 C:\Mounts\Data。
/// </summary>
public sealed class NtPathTranslator
{
    /// <summary>
    /// Windows 透明压缩（CompactOS）把文件内容存放在这个备用数据流里。对用户而言被读取的就是文件本身，
    /// 因此展示时去掉流名；带流名的路径也无法在资源管理器中定位。
    /// </summary>
    private const string CompressedDataStream = ":WofCompressedData";

    private readonly (string NtPrefix, string MountPrefix, VolumeInfo Volume)[] _ntMappings;
    private readonly (string MountPrefix, VolumeInfo Volume)[] _dosMappings;

    public NtPathTranslator(IEnumerable<VolumeInfo> volumes)
    {
        ArgumentNullException.ThrowIfNull(volumes);

        var volumeList = volumes.ToArray();

        _ntMappings = volumeList
            .Where(v => !string.IsNullOrWhiteSpace(v.NtDevicePath))
            .Select(v => (
                NtPrefix: v.NtDevicePath.TrimEnd('\\'),
                MountPrefix: v.PrimaryMountPrefix,
                Volume: v))
            .OrderByDescending(x => x.NtPrefix.Length)
            .ToArray();

        var dosList = new List<(string MountPrefix, VolumeInfo Volume)>();
        foreach (var vol in volumeList)
        {
            if (!string.IsNullOrWhiteSpace(vol.DriveLetter))
            {
                dosList.Add((vol.DriveLetter.TrimEnd('\\'), vol));
            }

            foreach (string mp in vol.MountPaths)
            {
                if (!string.IsNullOrWhiteSpace(mp))
                {
                    string normalized = mp.TrimEnd('\\');
                    if (!dosList.Any(d => d.Volume == vol && string.Equals(d.MountPrefix, normalized, StringComparison.OrdinalIgnoreCase)))
                    {
                        dosList.Add((normalized, vol));
                    }
                }
            }
        }

        // 长挂载路径优先（例如 C:\Mounts\Data 必须优先于 C:）
        _dosMappings = dosList
            .OrderByDescending(x => x.MountPrefix.Length)
            .ToArray();
    }

    /// <summary>
    /// 尝试根据 NT 设备路径或 DOS 盘符/目录挂载点前缀查找对应的逻辑卷。
    /// </summary>
    public bool TryMatchVolume(string? rawPath, out VolumeInfo? volume, out string translatedPath)
    {
        volume = null;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            translatedPath = rawPath ?? string.Empty;
            return false;
        }

        rawPath = RemoveCompressedDataStream(rawPath);
        translatedPath = rawPath;

        // 1. 先检查是否为 NT 设备路径（\Device\HarddiskVolumeX...）
        foreach (var (ntPrefix, mountPrefix, vol) in _ntMappings)
        {
            if (!rawPath.StartsWith(ntPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (rawPath.Length == ntPrefix.Length)
            {
                volume = vol;
                translatedPath = string.IsNullOrEmpty(mountPrefix) ? rawPath : $"{mountPrefix}\\";
                return true;
            }

            if (rawPath[ntPrefix.Length] == '\\')
            {
                volume = vol;
                translatedPath = string.IsNullOrEmpty(mountPrefix)
                    ? rawPath
                    : string.Concat(mountPrefix, rawPath.AsSpan(ntPrefix.Length));
                return true;
            }
        }

        // 2. 再检查是否已经是 DOS 盘符或目录挂载点路径（如 C:\Mounts\Data\... 或 D:\...）
        foreach (var (mountPrefix, vol) in _dosMappings)
        {
            if (!rawPath.StartsWith(mountPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (rawPath.Length == mountPrefix.Length || rawPath[mountPrefix.Length] == '\\')
            {
                volume = vol;
                translatedPath = rawPath;
                return true;
            }
        }

        return false;
    }

    private static string RemoveCompressedDataStream(string path) =>
        path.EndsWith(CompressedDataStream, StringComparison.OrdinalIgnoreCase) ? path[..^CompressedDataStream.Length] : path;

    public string Translate(string? rawPath, string? fallbackMountPrefix = null)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        rawPath = RemoveCompressedDataStream(rawPath);
        if (TryMatchVolume(rawPath, out _, out var translated))
        {
            return translated;
        }

        // ETW FileIO 事件常返回卷相对路径（如 \Users\foo\bar.dat），结合区段解析出的挂载点补全
        if (!string.IsNullOrWhiteSpace(fallbackMountPrefix) &&
            rawPath.StartsWith('\\') &&
            !rawPath.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) &&
            !rawPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return string.Concat(fallbackMountPrefix.TrimEnd('\\'), rawPath);
        }

        return rawPath;
    }
}
