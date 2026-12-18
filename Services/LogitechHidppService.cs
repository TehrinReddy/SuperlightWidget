using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SuperlightWidget.Services;

public sealed record SuperlightStatus(
    bool ReceiverConnected,
    bool MouseOnline,
    int BatteryPercent,
    int BatteryNextPercent,
    string ChargingState,
    bool IsCharging,
    double EstimatedHoursRemaining,
    int CurrentDpi,
    int DefaultDpi,
    int PollingRateHz,
    double RttMs,
    double RttMinMs,
    double RttAvgMs,
    double RttMaxMs,
    double JitterMs,
    long PacketsSent,
    long PacketsReceived,
    long PacketsDropped,
    double HidThroughputBytesPerSec,
    double LinkReliabilityPercent,
    string UsbLocationInfo,
    string DevicePath,
    string RawBatteryHex,
    string RawDpiHex,
    string RawRateHex
);

/// <summary>
/// Direct Win32 HID++ 2.0 service for Logitech G Pro X Superlight (VID 0x046D, PID 0xC547 LIGHTSPEED / 0xC094 Wired).
/// </summary>
public sealed class LogitechHidppService : IDisposable
{
    private const ushort VendorId = 0x046D;
    private static readonly ushort[] SupportedProductIds = [0xC547, 0xC094];
    private const ushort TargetUsagePage = 0xFF00;
    private const ushort TargetUsage = 0x0002;
    private const int ReportLength = 20;
    private const byte ReportIdLong = 0x11;
    private const byte SwId = 0x0A;

    private readonly object _ioLock = new();
    private SafeFileHandle? _handle;
    private string _devicePath = string.Empty;
    private string _usbLocation = "Port_#0002.Hub_#0004";
    private byte _deviceIndex = 0x01; // 0x01 wireless via LIGHTSPEED, 0xFF wired

    private byte _featBatteryIdx;
    private byte _featDpiIdx;
    private byte _featRateIdx;

    private long _packetsSent;
    private long _packetsReceived;
    private long _packetsDropped;
    private long _bytesTransferredWindow;
    private readonly Stopwatch _throughputClock = Stopwatch.StartNew();
    private long _throughputStartTicks;
    private double _lastThroughputBps;

    private double _rttMinMs = double.MaxValue;
    private double _rttMaxMs;
    private double _rttSumMs;
    private double _lastRttMs;
    private double _jitterMs;
    private long _rttSampleCount;

    private int _lastBatteryPct;
    private int _lastDpi = 800;
    private int _lastRateHz = 1000;

    public bool EnsureConnected()
    {
        lock (_ioLock)
        {
            if (_handle is { IsInvalid: false, IsClosed: false }) return true;

            CloseHandleUnsafe();
            if (TryFindDevice(out var path, out var location, out bool isWired))
            {
                var h = CreateFileW(
                    path,
                    GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    nint.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED,
                    nint.Zero);

                if (!h.IsInvalid)
                {
                    _handle = h;
                    _devicePath = path;
                    _usbLocation = location;
                    _deviceIndex = isWired ? (byte)0xFF : (byte)0x01;
                    _featBatteryIdx = 0;
                    _featDpiIdx = 0;
                    _featRateIdx = 0;
                    return true;
                }
                h.Dispose();
            }
            return false;
        }
    }

    public SuperlightStatus ReadStatus()
    {
        lock (_ioLock)
        {
            if (!EnsureConnected())
            {
                return OfflineStatus(receiverConnected: false, rawBat: "--", rawDpi: "--", rawRate: "--");
            }

            if (_featBatteryIdx == 0) _featBatteryIdx = ResolveFeatureIndexUnsafe(0x1004);
            if (_featDpiIdx == 0) _featDpiIdx = ResolveFeatureIndexUnsafe(0x2201);
            if (_featRateIdx == 0) _featRateIdx = ResolveFeatureIndexUnsafe(0x8060);

            if (_featBatteryIdx == 0)
            {
                // Receiver is plugged in, but mouse is asleep or unreachable
                return OfflineStatus(receiverConnected: true, rawBat: "SLEEP / UNREACHABLE", rawDpi: "--", rawRate: "--");
            }

            var sw = Stopwatch.StartNew();
            if (!TransferUnsafe(_featBatteryIdx, 0x10, [], out var batResp))
            {
                return OfflineStatus(receiverConnected: true, rawBat: "SLEEP / TIMEOUT", rawDpi: "--", rawRate: "--");
            }
            sw.Stop();
            RecordRtt(sw.Elapsed.TotalMilliseconds);

            if (batResp[2] == 0xFF)
            {
                return OfflineStatus(receiverConnected: true, rawBat: FormatHex(batResp), rawDpi: "--", rawRate: "--");
            }

            int pct = Math.Clamp((int)batResp[4], 0, 100);
            int nextPct = Math.Clamp((int)batResp[5], 0, 100);
            byte chargeCode = batResp[6];
            bool isCharging = chargeCode is 1 or 2 or 4;
            string chargeText = chargeCode switch
            {
                0 => "On Battery",
                1 => "⚡ Charging",
                2 => "⚡ Almost Full",
                3 => "🔌 Full",
                4 => "⚡ Slow Charge",
                _ => "On Battery"
            };
            _lastBatteryPct = pct;
            double estHours = pct * 0.70; // Superlight rated ~70h total

            int curDpi = _lastDpi;
            int defDpi = _lastDpi;
            string rawDpi = "--";
            if (_featDpiIdx != 0 && TransferUnsafe(_featDpiIdx, 0x20, [0x00], out var dpiResp) && dpiResp[2] != 0xFF)
            {
                curDpi = (dpiResp[5] << 8) | dpiResp[6];
                defDpi = (dpiResp[7] << 8) | dpiResp[8];
                if (curDpi > 0) _lastDpi = curDpi;
                rawDpi = FormatHex(dpiResp);
            }

            int rateHz = _lastRateHz;
            string rawRate = "--";
            if (_featRateIdx != 0 && TransferUnsafe(_featRateIdx, 0x10, [], out var rateResp) && rateResp[2] != 0xFF)
            {
                int interval = rateResp[4];
                if (interval > 0) rateHz = 1000 / interval;
                _lastRateHz = rateHz;
                rawRate = FormatHex(rateResp);
            }

            double rel = _packetsSent > 0 ? (_packetsReceived * 100.0 / _packetsSent) : 100.0;

            return new SuperlightStatus(
                ReceiverConnected: true,
                MouseOnline: true,
                BatteryPercent: pct,
                BatteryNextPercent: nextPct,
                ChargingState: chargeText,
                IsCharging: isCharging,
                EstimatedHoursRemaining: estHours,
                CurrentDpi: curDpi,
                DefaultDpi: defDpi,
                PollingRateHz: rateHz,
                RttMs: _lastRttMs,
                RttMinMs: _rttMinMs == double.MaxValue ? _lastRttMs : _rttMinMs,
                RttAvgMs: _rttSampleCount > 0 ? _rttSumMs / _rttSampleCount : 0,
                RttMaxMs: _rttMaxMs,
                JitterMs: _jitterMs,
                PacketsSent: _packetsSent,
                PacketsReceived: _packetsReceived,
                PacketsDropped: _packetsDropped,
                HidThroughputBytesPerSec: _lastThroughputBps,
                LinkReliabilityPercent: rel,
                UsbLocationInfo: _usbLocation,
                DevicePath: _devicePath,
                RawBatteryHex: FormatHex(batResp),
                RawDpiHex: rawDpi,
                RawRateHex: rawRate);
        }
    }

    public bool SetDpi(int dpi)
    {
        int clamped = Math.Clamp((dpi / 50) * 50, 100, 25600);
        lock (_ioLock)
        {
            if (!EnsureConnected()) return false;
            if (_featDpiIdx == 0) _featDpiIdx = ResolveFeatureIndexUnsafe(0x2201);
            if (_featDpiIdx == 0) return false;

            byte hi = (byte)(clamped >> 8);
            byte lo = (byte)(clamped & 0xFF);
            // 0x2201 func 3: setSensorDpi(sensorIdx=0, dpiHi, dpiLo)
            if (TransferUnsafe(_featDpiIdx, 0x30, [0x00, hi, lo], out var resp) && resp[2] != 0xFF)
            {
                _lastDpi = clamped;
                return true;
            }
            return false;
        }
    }

    public bool SetPollingRate(int hz)
    {
        if (hz != 125 && hz != 250 && hz != 500 && hz != 1000) return false;

        byte intervalMs = hz switch
        {
            125 => 8,
            250 => 4,
            500 => 2,
            _ => 1
        };

        lock (_ioLock)
        {
            if (!EnsureConnected()) return false;
            if (_featRateIdx == 0) _featRateIdx = ResolveFeatureIndexUnsafe(0x8060);
            if (_featRateIdx == 0) return false;

            // 0x8060 func 2: setReportRate(intervalMs)
            if (TransferUnsafe(_featRateIdx, 0x20, [intervalMs], out var resp) && resp[2] != 0xFF)
            {
                _lastRateHz = 1000 / intervalMs;
                return true;
            }
            return false;
        }
    }

    private byte ResolveFeatureIndexUnsafe(ushort featureId)
    {
        if (TransferUnsafe(0x00, 0x00, [(byte)(featureId >> 8), (byte)(featureId & 0xFF)], out var resp))
        {
            if (resp[2] != 0xFF) return resp[4];
        }
        return 0;
    }

    private bool TransferUnsafe(byte featIdx, byte funcBase, byte[] args, out byte[] response)
    {
        response = new byte[ReportLength];
        if (_handle is null || _handle.IsInvalid) return false;

        byte[] cmd = new byte[ReportLength];
        cmd[0] = ReportIdLong;
        cmd[1] = _deviceIndex;
        cmd[2] = featIdx;
        cmd[3] = (byte)((funcBase & 0xF0) | SwId);
        for (int i = 0; i < Math.Min(args.Length, ReportLength - 4); i++)
        {
            cmd[4 + i] = args[i];
        }

        _packetsSent++;
        if (!WriteReportUnsafe(cmd))
        {
            _packetsDropped++;
            CloseHandleUnsafe();
            UpdateThroughput(0);
            return false;
        }

        for (int attempt = 0; attempt < 6; attempt++)
        {
            if (!ReadReportUnsafe(out var resp, 250))
            {
                _packetsDropped++;
                UpdateThroughput(0);
                return false;
            }

            UpdateThroughput(ReportLength * 2);
            // Match our report ID + device index + either our feature/swId or HID++ error (0xFF)
            if (resp[0] == ReportIdLong && resp[1] == _deviceIndex &&
                ((resp[2] == featIdx && (resp[3] & 0x0F) == SwId) || resp[2] == 0xFF))
            {
                _packetsReceived++;
                response = resp;
                return true;
            }
        }

        _packetsDropped++;
        return false;
    }

    private SuperlightStatus OfflineStatus(bool receiverConnected, string rawBat, string rawDpi, string rawRate)
    {
        double rel = _packetsSent > 0 ? (_packetsReceived * 100.0 / _packetsSent) : 0;
        return new SuperlightStatus(
            ReceiverConnected: receiverConnected,
            MouseOnline: false,
            BatteryPercent: _lastBatteryPct,
            BatteryNextPercent: 0,
            ChargingState: receiverConnected ? "Mouse Asleep" : "No Receiver",
            IsCharging: false,
            EstimatedHoursRemaining: _lastBatteryPct * 0.70,
            CurrentDpi: _lastDpi,
            DefaultDpi: _lastDpi,
            PollingRateHz: _lastRateHz,
            RttMs: 0,
            RttMinMs: _rttMinMs == double.MaxValue ? 0 : _rttMinMs,
            RttAvgMs: _rttSampleCount > 0 ? _rttSumMs / _rttSampleCount : 0,
            RttMaxMs: _rttMaxMs,
            JitterMs: _jitterMs,
            PacketsSent: _packetsSent,
            PacketsReceived: _packetsReceived,
            PacketsDropped: _packetsDropped,
            HidThroughputBytesPerSec: _lastThroughputBps,
            LinkReliabilityPercent: rel,
            UsbLocationInfo: _usbLocation,
            DevicePath: _devicePath,
            RawBatteryHex: rawBat,
            RawDpiHex: rawDpi,
            RawRateHex: rawRate);
    }

    private void RecordRtt(double rtt)
    {
        _rttSumMs += rtt;
        _rttSampleCount++;
        if (rtt < _rttMinMs) _rttMinMs = rtt;
        if (rtt > _rttMaxMs) _rttMaxMs = rtt;
        if (_rttSampleCount > 1)
        {
            _jitterMs = (_jitterMs * 0.75) + (Math.Abs(rtt - _lastRttMs) * 0.25);
        }
        _lastRttMs = rtt;
    }

    private void UpdateThroughput(int bytes)
    {
        _bytesTransferredWindow += bytes;
        long nowTicks = _throughputClock.ElapsedTicks;
        double elapsed = (nowTicks - _throughputStartTicks) / (double)Stopwatch.Frequency;
        if (elapsed >= 1.0)
        {
            _lastThroughputBps = _bytesTransferredWindow / elapsed;
            _bytesTransferredWindow = 0;
            _throughputStartTicks = nowTicks;
        }
    }

    private static string FormatHex(byte[] buf) =>
        string.Join(" ", buf.Take(12).Select(b => b.ToString("X2")));

    private bool WriteReportUnsafe(byte[] report)
    {
        if (_handle is null || _handle.IsInvalid) return false;
        using var evt = new ManualResetEvent(false);
        var ov = new NativeOverlapped { EventHandle = evt.SafeWaitHandle.DangerousGetHandle() };
        bool ok = WriteFile(_handle, report, report.Length, out _, ref ov);
        if (!ok)
        {
            if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING) return false;
            if (!evt.WaitOne(250)) { CancelIo(_handle); return false; }
            return GetOverlappedResult(_handle, ref ov, out _, false);
        }
        return true;
    }

    private bool ReadReportUnsafe(out byte[] report, int timeoutMs)
    {
        report = new byte[ReportLength];
        if (_handle is null || _handle.IsInvalid) return false;
        using var evt = new ManualResetEvent(false);
        var ov = new NativeOverlapped { EventHandle = evt.SafeWaitHandle.DangerousGetHandle() };
        bool ok = ReadFile(_handle, report, report.Length, out uint bytesRead, ref ov);
        if (!ok)
        {
            if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING) return false;
            if (!evt.WaitOne(timeoutMs)) { CancelIo(_handle); return false; }
            if (!GetOverlappedResult(_handle, ref ov, out bytesRead, false)) return false;
        }
        return bytesRead >= 10;
    }

    private void CloseHandleUnsafe()
    {
        _handle?.Dispose();
        _handle = null;
    }

    private static bool TryFindDevice(out string foundPath, out string locationInfo, out bool isWired)
    {
        foundPath = string.Empty;
        locationInfo = "Port_#0002.Hub_#0004";
        isWired = false;

        HidD_GetHidGuid(out var hidGuid);
        nint devInfo = SetupDiGetClassDevsW(ref hidGuid, nint.Zero, nint.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == nint.Zero || devInfo == new nint(-1)) return false;

        try
        {
            var ifaceData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            uint idx = 0;
            while (SetupDiEnumDeviceInterfaces(devInfo, nint.Zero, ref hidGuid, idx++, ref ifaceData))
            {
                SetupDiGetDeviceInterfaceDetailW(devInfo, ref ifaceData, nint.Zero, 0, out uint reqSize, nint.Zero);
                if (reqSize == 0) continue;

                nint detailBuf = Marshal.AllocHGlobal((int)reqSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    var devInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                    if (!SetupDiGetDeviceInterfaceDetailW(devInfo, ref ifaceData, detailBuf, reqSize, out _, ref devInfoData))
                        continue;

                    string? path = Marshal.PtrToStringUni(detailBuf + 4);
                    if (string.IsNullOrEmpty(path)) continue;

                    string lower = path.ToLowerInvariant();
                    if (!lower.Contains($"vid_{VendorId:x4}")) continue;
                    if (!SupportedProductIds.Any(pid => lower.Contains($"pid_{pid:x4}"))) continue;

                    using var testHandle = CreateFileW(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, nint.Zero, OPEN_EXISTING, 0, nint.Zero);
                    if (testHandle.IsInvalid) continue;
                    if (!HidD_GetPreparsedData(testHandle, out nint preparsed)) continue;
                    try
                    {
                        if (HidP_GetCaps(preparsed, out var caps) >= 0 &&
                            caps.UsagePage == TargetUsagePage &&
                            caps.Usage == TargetUsage)
                        {
                            foundPath = path;
                            isWired = lower.Contains("pid_c094");
                            byte[] buf = new byte[512];
                            if (SetupDiGetDeviceRegistryPropertyW(devInfo, ref devInfoData, SPDRP_LOCATION_INFORMATION, out _, buf, (uint)buf.Length, out _))
                            {
                                string s = Encoding.Unicode.GetString(buf).TrimEnd('\0');
                                if (!string.IsNullOrWhiteSpace(s)) locationInfo = s;
                            }
                            return true;
                        }
                    }
                    finally { HidD_FreePreparsedData(preparsed); }
                }
                finally { Marshal.FreeHGlobal(detailBuf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(devInfo); }

        return false;
    }

    public void Dispose()
    {
        lock (_ioLock) { CloseHandleUnsafe(); }
    }

    #region Win32 Interop
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const int ERROR_IO_PENDING = 997;
    private const uint DIGCF_PRESENT = 0x02;
    private const uint DIGCF_DEVICEINTERFACE = 0x10;
    private const uint SPDRP_LOCATION_INFORMATION = 0x0D;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA { public uint cbSize; public Guid InterfaceClassGuid; public uint Flags; public nuint Reserved; }
    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public nuint Reserved; }
    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage; public ushort UsagePage; public ushort InputReportByteLength; public ushort OutputReportByteLength; public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort N1, N2, N3, N4, N5, N6, N7, N8, N9, N10;
    }

    [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid hidGuid);
    [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(SafeFileHandle h, out nint p);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(nint p);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(nint p, out HIDP_CAPS caps);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint SetupDiGetClassDevsW(ref Guid g, nint e, nint hwnd, uint f);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern bool SetupDiEnumDeviceInterfaces(nint d, nint i, ref Guid g, uint idx, ref SP_DEVICE_INTERFACE_DATA data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceInterfaceDetailW(nint d, ref SP_DEVICE_INTERFACE_DATA id, nint buf, uint sz, out uint req, nint di);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceInterfaceDetailW(nint d, ref SP_DEVICE_INTERFACE_DATA id, nint buf, uint sz, out uint req, ref SP_DEVINFO_DATA di);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceRegistryPropertyW(nint d, ref SP_DEVINFO_DATA di, uint prop, out uint rt, byte[] buf, uint sz, out uint req);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(nint d);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint acc, uint sh, nint sa, uint cd, uint fa, nint ht);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteFile(SafeFileHandle h, byte[] buf, int len, out uint w, ref NativeOverlapped ov);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(SafeFileHandle h, byte[] buf, int len, out uint r, ref NativeOverlapped ov);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetOverlappedResult(SafeFileHandle h, ref NativeOverlapped ov, out uint t, bool w);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CancelIo(SafeFileHandle h);
    #endregion
}
