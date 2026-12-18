using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Windows.Interop;

namespace SuperlightWidget.Services;

public sealed record MouseInputTelemetry(
    int LiveHz,
    int PeakHz,
    double ThroughputBytesPerSec,
    double CountsPerSec,
    double InchesPerSec,
    long TotalReports,
    long TotalClicks,
    long TotalScrolls,
    double TotalDistanceMeters
);

/// <summary>
/// Captures Win32 Raw Input (WM_INPUT with RIDEV_INPUTSINK) for real-time mouse polling rate, IPS, and throughput.
/// </summary>
public sealed class MouseInputTelemetryService : IDisposable
{
    private const int WM_INPUT = 0x00FF;
    private const int RIM_TYPEMOUSE = 0;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RIDEV_REMOVE = 0x00000001;
    private const ushort HID_USAGE_PAGE_GENERIC = 0x01;
    private const ushort HID_USAGE_GENERIC_MOUSE = 0x02;
    private const int MouseReportBytes = 14;

    private HwndSource? _hwndSource;
    private bool _rawInputRegistered;
    private readonly object _lock = new();

    private int _windowReports;
    private double _windowDistCounts;
    private readonly Stopwatch _windowClock = Stopwatch.StartNew();
    private long _windowStartTicks;

    private int _liveHz;
    private int _peakHz;
    private double _countsPerSec;
    private long _totalReports;
    private long _totalClicks;
    private long _totalScrolls;
    private double _totalDistCounts;

    public void Attach(nint hwnd)
    {
        if (hwnd == nint.Zero) return;

        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);

        var rid = new RAWINPUTDEVICE[]
        {
            new()
            {
                usUsagePage = HID_USAGE_PAGE_GENERIC,
                usUsage = HID_USAGE_GENERIC_MOUSE,
                dwFlags = RIDEV_INPUTSINK,
                hwndTarget = hwnd
            }
        };
        _rawInputRegistered = RegisterRawInputDevices(
            rid,
            1,
            (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
    }

    public MouseInputTelemetry Sample(int currentDpi)
    {
        lock (_lock)
        {
            long nowTicks = _windowClock.ElapsedTicks;
            double elapsed = (nowTicks - _windowStartTicks) / (double)Stopwatch.Frequency;
            if (elapsed >= 0.25)
            {
                _liveHz = (int)Math.Round(_windowReports / elapsed);
                if (_liveHz > _peakHz) _peakHz = _liveHz;
                _countsPerSec = _windowDistCounts / elapsed;
                _windowReports = 0;
                _windowDistCounts = 0;
                _windowStartTicks = nowTicks;
            }

            double dpi = Math.Max(100, currentDpi);
            double ips = _countsPerSec / dpi;
            double totalMeters = (_totalDistCounts / dpi) * 0.0254;
            double bps = _liveHz * MouseReportBytes;

            return new MouseInputTelemetry(
                LiveHz: _liveHz,
                PeakHz: _peakHz,
                ThroughputBytesPerSec: bps,
                CountsPerSec: _countsPerSec,
                InchesPerSec: ips,
                TotalReports: _totalReports,
                TotalClicks: _totalClicks,
                TotalScrolls: _totalScrolls,
                TotalDistanceMeters: totalMeters);
        }
    }

    public static int GetPointerSpeed()
    {
        int speed = 10;
        SystemParametersInfoW(SPI_GETMOUSESPEED, 0, ref speed, 0);
        return Math.Clamp(speed, 1, 20);
    }

    public static void SetPointerSpeed(int speed1To20)
    {
        int clamped = Math.Clamp(speed1To20, 1, 20);
        SystemParametersInfoW(SPI_SETMOUSESPEED, 0, (nint)clamped, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
    }

    public static bool GetMouseAcceleration()
    {
        int[] mouseParams = new int[3];
        SystemParametersInfoW(SPI_GETMOUSE, 0, mouseParams, 0);
        return mouseParams[2] != 0;
    }

    public static void SetMouseAcceleration(bool enabled)
    {
        int[] mouseParams = new int[3];
        SystemParametersInfoW(SPI_GETMOUSE, 0, mouseParams, 0);
        mouseParams[2] = enabled ? 1 : 0;
        SystemParametersInfoW(SPI_SETMOUSE, 0, mouseParams, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_INPUT)
        {
            handled = true;
            uint size = 0;
            GetRawInputData(lParam, RID_INPUT, nint.Zero, ref size, (uint)Marshal.SizeOf<RAWINPUTHEADER>());
            if (size > 0 && size <= 256)
            {
                nint buf = Marshal.AllocHGlobal((int)size);
                try
                {
                    if (GetRawInputData(lParam, RID_INPUT, buf, ref size, (uint)Marshal.SizeOf<RAWINPUTHEADER>()) == size)
                    {
                        var header = Marshal.PtrToStructure<RAWINPUTHEADER>(buf);
                        if (header.dwType == RIM_TYPEMOUSE)
                        {
                            var mouse = Marshal.PtrToStructure<RAWMOUSE>(buf + Marshal.SizeOf<RAWINPUTHEADER>());
                            lock (_lock)
                            {
                                _windowReports++;
                                _totalReports++;
                                double dist = Math.Sqrt((double)mouse.lLastX * mouse.lLastX + (double)mouse.lLastY * mouse.lLastY);
                                _windowDistCounts += dist;
                                _totalDistCounts += dist;

                                ushort bf = mouse.usButtonFlags;
                                const ushort buttonDownFlags = 0x0001 | 0x0004 | 0x0010 | 0x0040 | 0x0100;
                                if ((bf & buttonDownFlags) != 0)
                                    _totalClicks++;
                                if ((bf & 0x0400) != 0 || (bf & 0x0800) != 0)
                                    _totalScrolls++;
                            }
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
        }
        return nint.Zero;
    }

    public void Dispose()
    {
        if (_rawInputRegistered)
        {
            var remove = new RAWINPUTDEVICE[]
            {
                new()
                {
                    usUsagePage = HID_USAGE_PAGE_GENERIC,
                    usUsage = HID_USAGE_GENERIC_MOUSE,
                    dwFlags = RIDEV_REMOVE,
                    hwndTarget = nint.Zero
                }
            };
            RegisterRawInputDevices(remove, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            _rawInputRegistered = false;
        }
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
    }

    #region Win32 Interop
    private const uint SPI_GETMOUSE = 0x0003;
    private const uint SPI_SETMOUSE = 0x0004;
    private const uint SPI_GETMOUSESPEED = 0x0070;
    private const uint SPI_SETMOUSESPEED = 0x0071;
    private const uint SPIF_UPDATEINIFILE = 0x01;
    private const uint SPIF_SENDCHANGE = 0x02;

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public nint hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public nint hDevice;
        public nint wParam;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct RAWMOUSE
    {
        [FieldOffset(0)] public ushort usFlags;
        [FieldOffset(4)] public uint ulButtons;
        [FieldOffset(4)] public ushort usButtonFlags;
        [FieldOffset(6)] public ushort usButtonData;
        [FieldOffset(8)] public uint ulRawButtons;
        [FieldOffset(12)] public int lLastX;
        [FieldOffset(16)] public int lLastY;
        [FieldOffset(20)] public uint ulExtraInformation;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(nint hRawInput, uint uiCommand, nint pData, ref uint pcbSize, uint cbSizeHeader);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref int pvParam, uint fWinIni);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, nint pvParam, uint fWinIni);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, [In, Out] int[] pvParam, uint fWinIni);
    #endregion
}
