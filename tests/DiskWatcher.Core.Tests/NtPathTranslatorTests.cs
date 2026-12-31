using DiskWatcher.Core.Filtering;
using DiskWatcher.Core.Models;
using Xunit;

namespace DiskWatcher.Core.Tests;

public sealed class NtPathTranslatorTests
{
    private static NtPathTranslator CreateSampleTranslator()
    {
        var volumes = new[]
        {
            new VolumeInfo
            {
                DriveLetter = "C:",
                NtDevicePath = @"\Device\HarddiskVolume1"
            },
            new VolumeInfo
            {
                DriveLetter = "D:",
                NtDevicePath = @"\Device\HarddiskVolume10"
            },
            new VolumeInfo
            {
                DriveLetter = "E:",
                NtDevicePath = @"\Device\HarddiskVolume3"
            }
        };

        return new NtPathTranslator(volumes);
    }

    [Fact]
    public void Translate_DoesNotConfuseVolume1WithVolume10()
    {
        var translator = CreateSampleTranslator();

        string result = translator.Translate(@"\Device\HarddiskVolume10\Games\data.pak");

        Assert.Equal(@"D:\Games\data.pak", result);
    }

    [Fact]
    public void Translate_HandlesCaseInsensitiveDevicePrefixAndRootPath()
    {
        var translator = CreateSampleTranslator();

        Assert.Equal(@"C:\", translator.Translate(@"\device\harddiskvolume1"));
        Assert.Equal(@"E:\Logs\app.log", translator.Translate(@"\DEVICE\HARDDISKVOLUME3\Logs\app.log"));
    }

    [Fact]
    public void Translate_PrependsFallbackDriveForVolumeRelativePath()
    {
        var translator = CreateSampleTranslator();

        string result = translator.Translate(@"\Users\Alice\Documents\report.xlsx", fallbackMountPrefix: "D:");

        Assert.Equal(@"D:\Users\Alice\Documents\report.xlsx", result);
    }

    [Fact]
    public void Translate_PreservesUnknownDevicePathWithoutPrependingDrive()
    {
        var translator = CreateSampleTranslator();

        string result = translator.Translate(@"\Device\Mup\server\share\file.txt", fallbackMountPrefix: "C:");

        Assert.Equal(@"\Device\Mup\server\share\file.txt", result);
    }

    [Fact]
    public void Translate_HidesTransparentCompressionStream_ButKeepsOtherStreams()
    {
        var translator = CreateSampleTranslator();

        Assert.Equal(@"C:\Windows\a.dll", translator.Translate(@"\Device\HarddiskVolume1\Windows\a.dll:WofCompressedData"));
        Assert.True(translator.TryMatchVolume(@"\Device\HarddiskVolume1\Windows\a.dll:WofCompressedData", out _, out string matched));
        Assert.Equal(@"C:\Windows\a.dll", matched);
        Assert.Equal(@"C:\a.txt:Zone.Identifier", translator.Translate(@"\Device\HarddiskVolume1\a.txt:Zone.Identifier"));
    }

    [Fact]
    public void Translate_StripsDosNamespacePrefixesAndMatchesVolumeGuid()
    {
        var translator = new NtPathTranslator(
        [
            new VolumeInfo
            {
                DriveLetter = "D:",
                MountPaths = [@"D:\"],
                NtDevicePath = @"\Device\HarddiskVolume4",
                VolumeGuidPath = @"\\?\Volume{11111111-2222-3333-4444-555555555555}\"
            }
        ]);

        Assert.True(translator.TryMatchVolume(@"\??\D:\Games\save.bin", out var dosVol, out string dosTranslated));
        Assert.Equal("D:", dosVol!.DriveLetter);
        Assert.Equal(@"D:\Games\save.bin", dosTranslated);

        Assert.True(translator.TryMatchVolume(@"\\?\D:\Games\save.bin", out _, out string win32LongTranslated));
        Assert.Equal(@"D:\Games\save.bin", win32LongTranslated);

        Assert.True(translator.TryMatchVolume(@"\\?\Volume{11111111-2222-3333-4444-555555555555}\Data\log.txt", out var guidVol, out string guidTranslated));
        Assert.Equal("D:", guidVol!.DriveLetter);
        Assert.Equal(@"D:\Data\log.txt", guidTranslated);

        Assert.True(translator.TryMatchVolume(@"\??\Volume{11111111-2222-3333-4444-555555555555}\Data\log.txt", out _, out string ntGuidTranslated));
        Assert.Equal(@"D:\Data\log.txt", ntGuidTranslated);
    }
}
