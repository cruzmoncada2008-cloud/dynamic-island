using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace DynamicIsland;

static class Native
{
    [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref MemStatus m);
    [DllImport("user32.dll")] public static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool LockWorkStation();
    [DllImport("psapi.dll")] public static extern bool EmptyWorkingSet(IntPtr process);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    // WDA_EXCLUDEFROMCAPTURE (0x11) hides the island from screen captures, so it can grab what is behind it.
    [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out WinRect r);
    [StructLayout(LayoutKind.Sequential)] public struct WinRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);

    /// Screen pixels (physical coordinates) as a frozen WPF bitmap.
    public static BitmapSource CaptureScreen(int x, int y, int w, int h)
    {
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var bmp = CreateCompatibleBitmap(screen, w, h);
        try
        {
            var old = SelectObject(mem, bmp);
            BitBlt(mem, 0, 0, w, h, screen, x, y, 0x00CC0020 /* SRCCOPY */);
            SelectObject(mem, old);
            var src = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        finally { DeleteObject(bmp); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen); }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MemStatus
    {
        public uint Length, Load;
        public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirtual, AvailVirtual, AvailExtended;
    }
}

/// CPU / RAM / network sampled with plain Win32 calls (no PerformanceCounter, no WMI = tiny RAM).
sealed class SysStats
{
    long _idle, _kernel, _user, _rx, _tx;
    public double Cpu, Ram, UsedGb, TotalGb, Down, Up; // Down/Up in bytes per second

    public void Sample(double seconds)
    {
        Native.GetSystemTimes(out var idle, out var kernel, out var user);
        if (_kernel != 0) Cpu = CpuPercent(idle - _idle, kernel - _kernel, user - _user);
        (_idle, _kernel, _user) = (idle, kernel, user);

        var m = new Native.MemStatus { Length = (uint)Marshal.SizeOf<Native.MemStatus>() };
        Native.GlobalMemoryStatusEx(ref m);
        Ram = m.Load;
        TotalGb = m.TotalPhys / 1073741824.0;
        UsedGb = (m.TotalPhys - m.AvailPhys) / 1073741824.0;

        // ponytail: sums every "up" adapter, so VPN/Hyper-V virtual adapters can double count traffic.
        long rx = 0, tx = 0;
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var s = n.GetIPStatistics();
            rx += s.BytesReceived; tx += s.BytesSent;
        }
        if (_rx != 0) { Down = Math.Max(0, (rx - _rx) / seconds); Up = Math.Max(0, (tx - _tx) / seconds); }
        (_rx, _tx) = (rx, tx);
    }

    // GetSystemTimes kernel time already includes idle time.
    public static double CpuPercent(long idleD, long kernelD, long userD)
    {
        long total = kernelD + userD;
        return total <= 0 ? 0 : Math.Clamp(100.0 * (total - idleD) / total, 0, 100);
    }

    // Empty cells before day 1 in a month grid that starts on firstDay.
    public static int MonthOffset(DateTime first, DayOfWeek firstDay) => ((int)first.DayOfWeek - (int)firstDay + 7) % 7;

    public static string Rate(double b) =>
        b >= 1 << 20 ? $"{b / 1048576:0.0} MB/s" : b >= 1024 ? $"{b / 1024:0} KB/s" : $"{b:0} B/s";
}
