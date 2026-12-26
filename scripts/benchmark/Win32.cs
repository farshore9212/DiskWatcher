// benchmark.ps1 使用的界面操作与测量辅助。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Bench
{
    public static class Win32
    {
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);
        [DllImport("user32.dll")] public static extern int GetGuiResources(IntPtr process, int kind);
        [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int x, int y, uint data, UIntPtr extra);
        [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint action, uint param, IntPtr value, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Ansi)] private static extern int EnumDisplaySettingsA(string device, int mode, byte[] settings);
        [DllImport("user32.dll", CharSet = CharSet.Ansi)] private static extern int ChangeDisplaySettingsA(byte[] settings, int flags);

        [DllImport("kernel32.dll")] static extern bool QueryProcessCycleTime(IntPtr process, out ulong cycles);

        // 进程的 CPU 时间按时钟节拍（约 15 毫秒）记账，每秒只忙几毫秒的程序会被严重多记或漏记；CPU 周期数没有这个问题
        public static ulong GetCycles(IntPtr process)
        {
            ulong cycles;
            QueryProcessCycleTime(process, out cycles);
            return cycles;
        }

        public static void EnableAnimations() { SystemParametersInfoW(0x1043, 0, new IntPtr(1), 3); }

        public static string SetResolution(int width, int height)
        {
            for (int i = 0; ; i++)
            {
                var mode = new byte[156];
                BitConverter.GetBytes((short)156).CopyTo(mode, 36);
                if (EnumDisplaySettingsA(null, i, mode) == 0) return "没有合适的显示模式";
                if (BitConverter.ToInt32(mode, 108) == width && BitConverter.ToInt32(mode, 112) == height)
                {
                    return ChangeDisplaySettingsA(mode, 0) == 0 ? width + "x" + height : "切换失败";
                }
            }
        }

        public static void MoveMouse(int x, int y) { SetCursorPos(x, y); }

        public static void Click(int x, int y)
        {
            SetCursorPos(x - 3, y); Thread.Sleep(60);
            SetCursorPos(x, y); Thread.Sleep(80);
            mouse_event(2, 0, 0, 0, UIntPtr.Zero); mouse_event(4, 0, 0, 0, UIntPtr.Zero);
        }

        /// <summary>反复发送空消息，往返时间即界面线程当时被占用的时长。</summary>
        public static string MeasureLatency(IntPtr window, int milliseconds)
        {
            var samples = new List<double>();
            var total = Stopwatch.StartNew();
            while (total.ElapsedMilliseconds < milliseconds)
            {
                var watch = Stopwatch.StartNew();
                IntPtr result;
                SendMessageTimeout(window, 0, IntPtr.Zero, IntPtr.Zero, 0, 5000, out result);
                samples.Add(watch.Elapsed.TotalMilliseconds);
                Thread.Sleep(8);
            }
            samples.Sort();
            Func<double, string> at = p => samples[Math.Min(samples.Count - 1, (int)(samples.Count * p))].ToString("F1");
            return at(0.5) + " / " + at(0.95) + " / " + at(0.99) + " / " + samples[samples.Count - 1].ToString("F1") + " (n=" + samples.Count + ")";
        }

        public static void Capture(string path, int x, int y, int width, int height)
        {
            using (var bitmap = Grab(x, y, width, height))
            {
                var codec = ImageCodecInfo.GetImageEncoders().First(c => c.MimeType == "image/jpeg");
                var parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 82L);
                bitmap.Save(path, codec, parameters);
            }
        }

        /// <summary>按 WCAG 公式估算每段文字的对比度：区域内最常见的颜色视为背景，与它反差最大的像素视为文字。</summary>
        public static double[] Contrast(int[] rects)
        {
            var results = new double[rects.Length / 4];
            for (int i = 0; i < results.Length; i++)
            {
                int width = rects[i * 4 + 2], height = rects[i * 4 + 3];
                if (width <= 0 || height <= 0) continue;
                using (var bitmap = Grab(rects[i * 4], rects[i * 4 + 1], width, height))
                {
                    var counts = new Dictionary<int, int>();
                    for (int y = 0; y < height; y++)
                        for (int x = 0; x < width; x++)
                        {
                            int color = bitmap.GetPixel(x, y).ToArgb();
                            int count; counts.TryGetValue(color, out count); counts[color] = count + 1;
                        }
                    double background = Luminance(counts.OrderByDescending(c => c.Value).First().Key);
                    results[i] = counts.Keys.Max(c => { double l = Luminance(c); return (Math.Max(l, background) + 0.05) / (Math.Min(l, background) + 0.05); });
                }
            }
            return results;
        }

        private static Bitmap Grab(int x, int y, int width, int height)
        {
            var bitmap = new Bitmap(width, height);
            using (var graphics = Graphics.FromImage(bitmap)) graphics.CopyFromScreen(x, y, 0, 0, new Size(width, height));
            return bitmap;
        }

        private static double Luminance(int argb)
        {
            Func<int, double> channel = shift => { double c = ((argb >> shift) & 255) / 255.0; return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); };
            return 0.2126 * channel(16) + 0.7152 * channel(8) + 0.0722 * channel(0);
        }
    }
}
