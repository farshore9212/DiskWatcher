// 磁盘负载生成器：结束时以 JSON 输出实际完成的次数与字节数，用来核对 DiskWatcher 的统计。
// 由 benchmark.ps1 用系统自带的 csc 编译，因此只使用 C# 5 语法。
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

internal static class LoadGen
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool WriteFile(IntPtr file, IntPtr buffer, int length, out int written, NativeOverlapped* overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool ReadFile(IntPtr file, IntPtr buffer, int length, out int read, NativeOverlapped* overlapped);

    [DllImport("kernel32.dll")]
    private static extern IntPtr VirtualAlloc(IntPtr address, IntPtr size, uint type, uint protect);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static long _ops;
    private static long _bytes;

    private static int Main(string[] args)
    {
        int seconds = int.Parse(args[1]);
        var watch = Stopwatch.StartNew();
        switch (args[0])
        {
            case "light": return Light(seconds, args.Length > 2 ? args[2] : Path.GetTempPath());
            case "disk": RunThreads(int.Parse(args[2]), seconds, DirectIo); break;
            case "cache": RunThreads(int.Parse(args[2]), seconds, CachedReads); break;
            case "churn": return Churn(seconds);
        }

        Console.WriteLine("{{ \"ops\": {0}, \"bytes\": {1}, \"seconds\": {2:F2} }}", _ops, _bytes, watch.Elapsed.TotalSeconds);
        return 0;
    }

    /// <summary>日常负载：每隔几百毫秒写入一批数据。</summary>
    private static int Light(int seconds, string directory)
    {
        string path = Path.Combine(directory, "diskwatcher-bench-light.tmp");
        var buffer = new byte[256 * 1024];
        var random = new Random(7);
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed.TotalSeconds < seconds)
        {
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 4096, FileOptions.WriteThrough))
            {
                for (int i = 0; i < 48; i++) stream.Write(buffer, 0, buffer.Length);
            }
            Thread.Sleep(random.Next(150, 600));
        }
        File.Delete(path);
        return 0;
    }

    private static void RunThreads(int count, int seconds, Action<int, Func<bool>> body)
    {
        var watch = Stopwatch.StartNew();
        var threads = new Thread[count];
        for (int i = 0; i < count; i++)
        {
            int index = i;
            threads[i] = new Thread(() => body(index, () => watch.Elapsed.TotalSeconds < seconds));
            threads[i].Start();
        }
        foreach (var thread in threads) thread.Join();
    }

    /// <summary>绕过缓存的 4 KB 随机读写，每一次都会产生真实的硬盘 I/O。</summary>
    private static unsafe void DirectIo(int index, Func<bool> keepRunning)
    {
        const int size = 4096;
        const int blocks = 8192;
        string path = Path.Combine(Path.GetTempPath(), "diskwatcher-bench-" + index + ".tmp");
        // 预先铺满的内容也直写硬盘并计入总量，否则与 DiskWatcher 的统计对不上
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough)) stream.Write(new byte[size * blocks], 0, size * blocks);

        IntPtr file = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x20000000 | 0x80000000, IntPtr.Zero);
        IntPtr buffer = VirtualAlloc(IntPtr.Zero, new IntPtr(size), 0x3000, 4);
        var random = new Random(index);
        long ops = 0;
        while (keepRunning())
        {
            var overlapped = new NativeOverlapped { OffsetLow = random.Next(blocks) * size };
            int transferred;
            bool ok = (ops & 1) == 0
                ? WriteFile(file, buffer, size, out transferred, &overlapped)
                : ReadFile(file, buffer, size, out transferred, &overlapped);
            if (!ok) throw new IOException("I/O 失败：" + Marshal.GetLastWin32Error());
            ops++;
        }
        CloseHandle(file);
        File.Delete(path);
        Interlocked.Add(ref _ops, ops);
        Interlocked.Add(ref _bytes, (ops + blocks) * size);
    }

    /// <summary>由系统缓存完成的 4 KB 顺序读取，每秒可达数十万次，用来压测“文件读写”模式。</summary>
    private static void CachedReads(int index, Func<bool> keepRunning)
    {
        const int size = 4096;
        string path = Path.Combine(Path.GetTempPath(), "diskwatcher-bench-cache-" + index + ".tmp");
        File.WriteAllBytes(path, new byte[16 * 1024 * 1024]);
        var buffer = new byte[size];
        long ops = 0;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1))
        {
            while (keepRunning())
            {
                if (stream.Read(buffer, 0, size) == 0) { stream.Position = 0; continue; }
                ops++;
            }
        }
        File.Delete(path);
        Interlocked.Add(ref _ops, ops);
        Interlocked.Add(ref _bytes, ops * size);
    }

    /// <summary>不断创建不同名称的文件和短命进程。</summary>
    private static int Churn(int seconds)
    {
        string directory = Path.Combine(Path.GetTempPath(), "diskwatcher-bench-churn");
        Directory.CreateDirectory(directory);
        var watch = Stopwatch.StartNew();
        var buffer = new byte[16 * 1024];
        int files = 0, processes = 0;
        while (watch.Elapsed.TotalSeconds < seconds)
        {
            for (int i = 0; i < 40; i++, files++)
            {
                string path = Path.Combine(directory, "file-" + files + "-" + Guid.NewGuid().ToString("N") + ".tmp");
                using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough)) stream.Write(buffer, 0, buffer.Length);
                File.Delete(path);
            }

            var info = new ProcessStartInfo("cmd.exe", "/c echo x > \"" + Path.Combine(directory, "p.txt") + "\"") { UseShellExecute = false, CreateNoWindow = true };
            using (var process = Process.Start(info)) process.WaitForExit();
            processes++;
        }
        Directory.Delete(directory, true);
        Console.WriteLine("{{ \"files\": {0}, \"processes\": {1} }}", files, processes);
        return 0;
    }
}
