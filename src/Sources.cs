using System.Runtime.InteropServices;
using System.Text;

namespace VRCStream;

public record CaptureSource(string Key, string Label, bool IsWindow, IntPtr Handle)
{
    public override string ToString() => Label;
}

/// Lists monitors and top-level windows that gfxcapture can grab (by HMONITOR / HWND).
public static class Sources
{
    public static List<CaptureSource> List(IntPtr exclude)
    {
        var list = new List<CaptureSource>();

        int n = 0;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr dc, ref RECT r, IntPtr data) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            GetMonitorInfo(h, ref mi);
            n++;
            int w = mi.rcMonitor.Right - mi.rcMonitor.Left, ht = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
            bool main = (mi.dwFlags & 1) != 0;
            list.Add(new($"mon:{mi.szDevice}", $"Display {n}  ·  {w}×{ht}{(main ? "  (main)" : "")}", false, h));
            return true;
        }, IntPtr.Zero);

        EnumWindows((h, _) =>
        {
            if (h == exclude || !IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero) return true;
            if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            int len = GetWindowTextLength(h);
            if (len == 0) return true;
            var sb = new StringBuilder(len + 1);
            GetWindowText(h, sb, sb.Capacity);
            var title = sb.ToString();
            if (title == "Program Manager") return true;
            var shown = title.Length > 55 ? title[..52] + "…" : title;
            list.Add(new($"win:{title}", $"Window  ·  {shown}", true, h));
            return true;
        }, IntPtr.Zero);

        return list;
    }

    const uint GW_OWNER = 4;
    const int DWMWA_CLOAKED = 14;

    delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);
    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX info);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc proc, IntPtr data);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
}
