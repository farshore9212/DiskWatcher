using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DiskWatcher.App.Infrastructure;

/// <summary>
/// 附加属性：为 Image 异步加载可执行文件的图标。
/// 只用 user32 读取文件自身的图标资源，不经过 Shell，因此不会把第三方 Shell 扩展加载进提权进程。
/// </summary>
public static class ProcessIcon
{
    private const int IconPixels = 32;
    private const int MaxCachedIcons = 512;
    private static readonly ConcurrentDictionary<string, Task<ImageSource?>> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static readonly DependencyProperty PathProperty = DependencyProperty.RegisterAttached(
        "Path", typeof(string), typeof(ProcessIcon), new PropertyMetadata(null, OnPathChanged));

    public static string? GetPath(Image element) => (string?)element.GetValue(PathProperty);

    public static void SetPath(Image element, string? value) => element.SetValue(PathProperty, value);

    private static async void OnPathChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var image = (Image)d;
        image.Source = null;
        if (e.NewValue is not string { Length: > 0 } path)
        {
            return;
        }

        if (Cache.Count > MaxCachedIcons)
        {
            Cache.Clear();
        }

        ImageSource? source;
        try
        {
            // 程序可能位于响应缓慢的网络盘，必须在后台读取
            source = await Cache.GetOrAdd(path, static p => Task.Run(ImageSource? () => Load(p)));
        }
        catch
        {
            Cache.TryRemove(path, out _);
            return;
        }

        // 行容器会被回收复用，等待期间可能已改为显示另一个进程
        if (GetPath(image) == path)
        {
            image.Source = source;
        }
    }

    private static BitmapSource? Load(string path)
    {
        var handles = new IntPtr[1];
        try
        {
            if (PrivateExtractIcons(path, 0, IconPixels, IconPixels, handles, null, 1, 0) != 1 || handles[0] == IntPtr.Zero)
            {
                return null;
            }

            var source = Imaging.CreateBitmapSourceFromHIcon(handles[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();
            return source;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (handles[0] != IntPtr.Zero)
            {
                DestroyIcon(handles[0]);
            }
        }
    }

    [DllImport("user32.dll", EntryPoint = "PrivateExtractIconsW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PrivateExtractIcons(
        string fileName, int iconIndex, int width, int height, [Out] IntPtr[] icons, uint[]? iconIds, uint iconCount, uint flags);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
