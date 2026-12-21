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

        string result = translator.Translate(@"\Users\Alice\Documents\report.xlsx", fallbackDriveLetter: "D:");

        Assert.Equal(@"D:\Users\Alice\Documents\report.xlsx", result);
    }

    [Fact]
    public void Translate_PreservesUnknownDevicePathWithoutPrependingDrive()
    {
        var translator = CreateSampleTranslator();

        string result = translator.Translate(@"\Device\Mup\server\share\file.txt", fallbackDriveLetter: "C:");

        Assert.Equal(@"\Device\Mup\server\share\file.txt", result);
    }
}
