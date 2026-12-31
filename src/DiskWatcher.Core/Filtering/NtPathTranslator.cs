using DiskWatcher.Core.Models;

namespace DiskWatcher.Core.Filtering;

/// <summary>
/// 将 Windows NT 内核设备路径（例如 \Device\HarddiskVolume3\foo.txt）、卷 GUID 路径（\\?\Volume{...}\ 或 \??\Volume{...}\）
/// 以及 DOS 命名空间路径（\??\C:\、\\?\C:\）转换为标准盘符或 NTFS 目录挂载点路径。
/// 按前缀长度降序匹配并验证分隔符边界，避免 HarddiskVolume1 误匹配 HarddiskVolume10 或 C:\ 误匹配 C:\Mounts\Data。
/// </summary>
public sealed class NtPathTranslator
{
    /// <summary>
    /// Windows 透明压缩（CompactOS）把文件内容存放在这个备用数据流里。对用户而言被读取的就是文件本身，
    /// 因此展示时去掉流名；带流名的路径也无法在资源管理器中定位。
    /// </summary>
    private const string CompressedDataStream = ":WofCompressedData";
    private const string DosDevicePrefix = @"\??\";
    private const string ExtendedPathPrefix = @"\\?\";

    private readonly (string Prefix, string MountPrefix, VolumeInfo Volume)[] _ntAndGuidMappings;
    private readonly (string MountPrefix, VolumeInfo Volume)[] _dosMappings;

    public NtPathTranslator(IEnumerable<VolumeInfo> volumes)
    {
        ArgumentNullException.ThrowIfNull(volumes);

        var volumeList = volumes.ToArray();
        _ntAndGuidMappings = BuildNtAndGuidMappings(volumeList);
        _dosMappings = BuildDosMappings(volumeList);
    }

    /// <summary>
    /// 尝试根据 NT 设备路径、卷 GUID 路径或 DOS 盘符/目录挂载点前缀查找对应的逻辑卷。
    /// </summary>
    public bool TryMatchVolume(string? rawPath, out VolumeInfo? volume, out string translatedPath)
    {
        volume = null;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            translatedPath = rawPath ?? string.Empty;
            return false;
        }

        string cleaned = RemoveCompressedDataStream(rawPath);
        translatedPath = cleaned;

        if (TryMatchPrefixTable(cleaned, _ntAndGuidMappings, out volume, out translatedPath))
        {
            return true;
        }

        string normalizedDos = StripDosDriveNamespace(cleaned);
        if (TryMatchDosTable(normalizedDos, out volume))
        {
            translatedPath = normalizedDos;
            return true;
        }

        return false;
    }

    public string Translate(string? rawPath, string? fallbackMountPrefix = null)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        string cleaned = RemoveCompressedDataStream(rawPath);
        if (TryMatchVolume(cleaned, out _, out var translated))
        {
            return translated;
        }

        string normalizedDos = StripDosDriveNamespace(cleaned);
        if (!ReferenceEquals(normalizedDos, cleaned))
        {
            return normalizedDos;
        }

        // ETW FileIO 事件常返回卷相对路径（如 \Users\foo\bar.dat），结合区段解析出的挂载点补全
        if (!string.IsNullOrWhiteSpace(fallbackMountPrefix) &&
            cleaned.StartsWith('\\') &&
            !cleaned.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase) &&
            !cleaned.StartsWith(DosDevicePrefix, StringComparison.Ordinal) &&
            !cleaned.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return string.Concat(fallbackMountPrefix.TrimEnd('\\'), cleaned);
        }

        return cleaned;
    }

    private static (string Prefix, string MountPrefix, VolumeInfo Volume)[] BuildNtAndGuidMappings(VolumeInfo[] volumes)
    {
        var list = new List<(string Prefix, string MountPrefix, VolumeInfo Volume)>(volumes.Length * 2);
        foreach (var vol in volumes)
        {
            string mount = vol.PrimaryMountPrefix;
            if (!string.IsNullOrWhiteSpace(vol.NtDevicePath))
            {
                list.Add((vol.NtDevicePath.TrimEnd('\\'), mount, vol));
            }

            if (!string.IsNullOrWhiteSpace(vol.VolumeGuidPath))
            {
                string trimmedGuid = vol.VolumeGuidPath.TrimEnd('\\');
                list.Add((trimmedGuid, mount, vol));
                if (trimmedGuid.StartsWith(ExtendedPathPrefix, StringComparison.Ordinal))
                {
                    list.Add((string.Concat(DosDevicePrefix, trimmedGuid.AsSpan(ExtendedPathPrefix.Length)), mount, vol));
                }
            }
        }

        return list.OrderByDescending(static x => x.Prefix.Length).ToArray();
    }

    private static (string MountPrefix, VolumeInfo Volume)[] BuildDosMappings(VolumeInfo[] volumes)
    {
        var dosList = new List<(string MountPrefix, VolumeInfo Volume)>();
        foreach (var vol in volumes)
        {
            AddMountIfNew(dosList, vol.DriveLetter, vol);
            foreach (string mp in vol.MountPaths)
            {
                AddMountIfNew(dosList, mp, vol);
            }
        }

        // 长挂载路径优先（例如 C:\Mounts\Data 必须优先于 C:）
        return dosList.OrderByDescending(static x => x.MountPrefix.Length).ToArray();
    }

    private static void AddMountIfNew(List<(string MountPrefix, VolumeInfo Volume)> list, string path, VolumeInfo vol)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string normalized = path.TrimEnd('\\');
        if (!list.Any(d => d.Volume == vol && string.Equals(d.MountPrefix, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add((normalized, vol));
        }
    }

    private static bool TryMatchPrefixTable(
        string path,
        (string Prefix, string MountPrefix, VolumeInfo Volume)[] table,
        out VolumeInfo? volume,
        out string translatedPath)
    {
        foreach (var (prefix, mountPrefix, vol) in table)
        {
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (path.Length == prefix.Length)
            {
                volume = vol;
                translatedPath = string.IsNullOrEmpty(mountPrefix) ? path : $"{mountPrefix}\\";
                return true;
            }

            if (path[prefix.Length] == '\\')
            {
                volume = vol;
                translatedPath = string.IsNullOrEmpty(mountPrefix)
                    ? path
                    : string.Concat(mountPrefix, path.AsSpan(prefix.Length));
                return true;
            }
        }

        volume = null;
        translatedPath = path;
        return false;
    }

    private bool TryMatchDosTable(string path, out VolumeInfo? volume)
    {
        foreach (var (mountPrefix, vol) in _dosMappings)
        {
            if (path.StartsWith(mountPrefix, StringComparison.OrdinalIgnoreCase) &&
                (path.Length == mountPrefix.Length || path[mountPrefix.Length] == '\\'))
            {
                volume = vol;
                return true;
            }
        }

        volume = null;
        return false;
    }

    /// <summary>仅当 \??\ 或 \\?\ 后紧跟盘符（如 X:\）时去掉命名空间前缀；\\?\Volume{...} 保持原样。</summary>
    private static string StripDosDriveNamespace(string path)
    {
        if (path.Length >= 6 &&
            (path.StartsWith(DosDevicePrefix, StringComparison.Ordinal) ||
             path.StartsWith(ExtendedPathPrefix, StringComparison.Ordinal)) &&
            char.IsAsciiLetter(path[4]) &&
            path[5] == ':')
        {
            return path[4..];
        }

        return path;
    }

    private static string RemoveCompressedDataStream(string path) =>
        path.EndsWith(CompressedDataStream, StringComparison.OrdinalIgnoreCase) ? path[..^CompressedDataStream.Length] : path;
}
