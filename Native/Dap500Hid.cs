using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Dap500Bridge.Core;

namespace Dap500Bridge.Native;

/// <summary>
/// Overlapped USB HID reader + LED/backlight Feature Report writer for the
/// WingFlex DAP 500 Digital Autopilot Panel (VID 0xC687, PID 0xB216).
///
/// Input Report (Report ID 0x01, 5 bytes):
///   Byte 0    : Report ID (0x01)
///   Byte 1..3 : 20-bit button/encoder mask (bits 0..19 -> HID buttons 1..20)
///               Encoders pulse bit pairs in Byte 1:
///                 HDG  : bit 0 (DEC), bit 1 (INC)
///                 NOSE : bit 3 (DOWN), bit 4 (UP)
///                 ALT  : bit 5 (DEC), bit 6 (INC)
///               Push buttons: bit 2 (HDG_PUSH), bits 7..19 (ALT_PUSH + 12 AP keys)
///   Byte 4    : 8-bit auxiliary axis (0..128)
///
/// Feature Report (Report ID 0x02, 5 bytes):
///   Byte 0 : Report ID (0x02)
///   Byte 1 : LED bitmask low  (bits 0..7: APR, NAV, TRK, HDG, AP, FD, LVL, YD)
///   Byte 2 : LED bitmask high (bits 0..3: IAS, VNAV, VS, ALT)
///   Byte 3 : Backlight brightness (0..255)
///   Byte 4 : 0x00
/// </summary>
public sealed class Dap500Hid : IDisposable
{
    public const ushort VendorId = 0xC687;
    public const ushort ProductId = 0xB216;
    private const ushort ExpectedUsagePage = 0x0001;
    private const ushort ExpectedUsage = 0x0004;

    private readonly CancellationTokenSource _cts = new();
    private readonly object _writeGate = new();
    private SafeFileHandle? _activeHandle;
    private Thread? _thread;
    private volatile bool _connected;
    private string _deviceName = "WINGFLEX DAP500";

    private DapLed _desiredLeds = DapLed.None;
    private byte _desiredBacklight = 0;
    private DapLed _lastSentLeds = (DapLed)0xFFFF;
    private int _lastSentBacklight = -1;

    public bool Connected => _connected;
    public string DeviceName => _deviceName;

    public event Action<bool>? ConnectionChanged;
    public event Action<int, string>? ButtonPressed;
    public event Action<int, string>? ButtonReleased;

    public void Start()
    {
        if (_thread != null) return;
        _thread = new Thread(ReadLoop)
        {
            Name = "DAP500-HID",
            IsBackground = true
        };
        _thread.Start();
    }

    /// <summary>
    /// Updates the 12 AP mode LEDs and panel backlight via HID Feature Report 0x02.
    /// Safe to call from any thread; only transmits when values change (unless force=true).
    /// </summary>
    public bool SetLeds(DapLed leds, byte backlight, bool force = false)
    {
        lock (_writeGate)
        {
            _desiredLeds = leds;
            _desiredBacklight = backlight;

            if (!force && leds == _lastSentLeds && backlight == _lastSentBacklight)
                return true;

            if (_activeHandle == null || _activeHandle.IsInvalid || _activeHandle.IsClosed)
                return false;

            var buf = new byte[5];
            buf[0] = 0x02;
            buf[1] = (byte)((ushort)leds & 0xFF);
            buf[2] = (byte)(((ushort)leds >> 8) & 0x0F);
            buf[3] = backlight;
            buf[4] = 0x00;

            bool ok = Win32.HidD_SetFeature(_activeHandle, buf, (uint)buf.Length);
            if (ok)
            {
                _lastSentLeds = leds;
                _lastSentBacklight = backlight;
            }
            return ok;
        }
    }

    public void Dispose()
    {
        // Turn off LEDs and backlight cleanly on exit
        try { SetLeds(DapLed.None, 0, force: true); } catch { }

        _cts.Cancel();
        _thread?.Join(1500);
        _cts.Dispose();
    }

    private void SetConnected(bool value)
    {
        if (_connected == value) return;
        _connected = value;
        ConnectionChanged?.Invoke(value);
    }

    private void ReadLoop()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            var path = FindDevicePath();
            if (path == null)
            {
                SetConnected(false);
                WaitCancelable(2000, token);
                continue;
            }

            SafeFileHandle? handle = null;
            IntPtr preparsed = IntPtr.Zero;
            IntPtr waitEvent = IntPtr.Zero;

            try
            {
                handle = Win32.CreateFile(
                    path,
                    Win32.GenericRead | Win32.GenericWrite,
                    Win32.FileShareRead | Win32.FileShareWrite,
                    IntPtr.Zero,
                    Win32.OpenExisting,
                    Win32.FileFlagOverlapped,
                    IntPtr.Zero);

                if (handle.IsInvalid)
                {
                    // Fallback to read-only if write access is unavailable
                    handle = Win32.CreateFile(
                        path,
                        Win32.GenericRead,
                        Win32.FileShareRead | Win32.FileShareWrite,
                        IntPtr.Zero,
                        Win32.OpenExisting,
                        Win32.FileFlagOverlapped,
                        IntPtr.Zero);
                }

                if (handle.IsInvalid)
                {
                    Log.Warn($"DAP500 open failed (win32 {Marshal.GetLastWin32Error()})");
                    SetConnected(false);
                    WaitCancelable(2000, token);
                    continue;
                }

                var prod = new StringBuilder(128);
                if (Win32.HidD_GetProductString(handle, prod, (uint)(prod.Capacity * 2)))
                {
                    var trimmed = prod.ToString().TrimEnd('\0').Trim();
                    if (trimmed.Length > 0) _deviceName = trimmed;
                }

                if (!Win32.HidD_GetPreparsedData(handle, out preparsed))
                {
                    Log.Warn("DAP500 HidD_GetPreparsedData failed");
                    WaitCancelable(2000, token);
                    continue;
                }

                var caps = new Win32.HidpCaps();
                if (Win32.HidP_GetCaps(preparsed, ref caps) != Win32.HidpStatusSuccess || caps.InputReportByteLength < 5)
                {
                    Log.Warn("DAP500 HidP_GetCaps failed");
                    WaitCancelable(2000, token);
                    continue;
                }

                waitEvent = Win32.CreateEvent(IntPtr.Zero, true, false, null);
                if (waitEvent == IntPtr.Zero)
                {
                    WaitCancelable(2000, token);
                    continue;
                }

                lock (_writeGate)
                {
                    _activeHandle = handle;
                    _lastSentLeds = (DapLed)0xFFFF;
                    _lastSentBacklight = -1;
                }

                Log.Info($"DAP500 connected: {_deviceName} (in={caps.InputReportByteLength}B, feat={caps.FeatureReportByteLength}B)");
                SetConnected(true);

                // Push current desired LED/backlight state immediately on connect
                SetLeds(_desiredLeds, _desiredBacklight, force: true);
                long lastKeepAliveMs = Environment.TickCount64;

                var buffer = new byte[caps.InputReportByteLength];
                uint prevButtonMask = 0;
                bool firstReport = true;

                while (!token.IsCancellationRequested)
                {
                    Win32.ResetEvent(waitEvent);
                    var ov = new NativeOverlapped { EventHandle = waitEvent };

                    bool ok = Win32.ReadFile(handle, buffer, (uint)buffer.Length, out uint bytesRead, ref ov);
                    if (!ok)
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != Win32.ErrorIoPending)
                        {
                            Log.Warn($"DAP500 read failed (win32 {err}) — reconnecting");
                            break;
                        }

                        while (!token.IsCancellationRequested)
                        {
                            uint wait = Win32.WaitForSingleObject(waitEvent, 250);
                            if (wait == Win32.WaitObject0) break;
                            if (wait != Win32.WaitTimeout) break;

                            // DAP500 firmware sleeps LEDs/backlight after ~10s without a Feature Report 0x02;
                            // send a 2-second keep-alive heartbeat so lighting stays rock-solid.
                            long nowMs = Environment.TickCount64;
                            if (nowMs - lastKeepAliveMs >= 2000)
                            {
                                lastKeepAliveMs = nowMs;
                                SetLeds(_desiredLeds, _desiredBacklight, force: true);
                            }
                        }

                        if (token.IsCancellationRequested)
                        {
                            Win32.CancelIoEx(handle, ref ov);
                            Win32.GetOverlappedResult(handle, ref ov, out _, true);
                            break;
                        }

                        if (!Win32.GetOverlappedResult(handle, ref ov, out bytesRead, false))
                        {
                            int err2 = Marshal.GetLastWin32Error();
                            Log.Warn($"DAP500 overlapped read ended (win32 {err2}) — reconnecting");
                            break;
                        }
                    }

                    if (bytesRead < 5 || buffer[0] != 0x01) continue;

                    uint rawMask = (uint)(buffer[1] | (buffer[2] << 8) | (buffer[3] << 16));

                    // Encoder bits in byte 1:
                    //   HDG  : bit 0 (DEC), bit 1 (INC)
                    //   NOSE : bit 3 (DOWN), bit 4 (UP)
                    //   ALT  : bit 5 (DEC), bit 6 (INC)
                    const uint EncoderMask = (1u << 0) | (1u << 1) | (1u << 3) | (1u << 4) | (1u << 5) | (1u << 6);
                    uint buttonMask = rawMask & ~EncoderMask & 0x000FFFFFu;

                    if (firstReport)
                    {
                        prevButtonMask = buttonMask;
                        firstReport = false;
                        continue;
                    }

                    // 1. Fire rotary encoders on every report where A ^ B == 1 (matches WingFlexApp3)
                    CheckEncoderPair(rawMask, 0, 1); // HDG_DEC (#1) / HDG_INC (#2)
                    CheckEncoderPair(rawMask, 3, 4); // NOSE_DOWN (#4) / NOSE_UP (#5)
                    CheckEncoderPair(rawMask, 5, 6); // ALT_DEC (#6) / ALT_INC (#7)

                    // 2. Fire edge-triggered push buttons (supports short + long press)
                    uint diff = buttonMask ^ prevButtonMask;
                    if (diff != 0)
                    {
                        for (int bit = 0; bit < 20; bit++)
                        {
                            uint m = 1u << bit;
                            if ((diff & m) == 0) continue;
                            int id = bit + 1;
                            if ((buttonMask & m) != 0)
                                ButtonPressed?.Invoke(id, DapControls.NameOf(id));
                            else
                                ButtonReleased?.Invoke(id, DapControls.NameOf(id));
                        }
                        prevButtonMask = buttonMask;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("DAP500 HID loop error", ex);
            }
            finally
            {
                lock (_writeGate)
                {
                    _activeHandle = null;
                }
                SetConnected(false);
                if (waitEvent != IntPtr.Zero) Win32.CloseHandle(waitEvent);
                if (preparsed != IntPtr.Zero) Win32.HidD_FreePreparsedData(preparsed);
                handle?.Dispose();
            }

            WaitCancelable(1500, token);
        }
    }

    private void CheckEncoderPair(uint rawMask, int decBit, int incBit)
    {
        bool dec = (rawMask & (1u << decBit)) != 0;
        bool inc = (rawMask & (1u << incBit)) != 0;
        if (dec == inc) return;

        int id = dec ? decBit + 1 : incBit + 1;
        ButtonPressed?.Invoke(id, DapControls.NameOf(id));
    }

    private static string? FindDevicePath()
    {
        Win32.HidD_GetHidGuid(out var hidGuid);
        var set = Win32.SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero,
            Win32.DigcfPresent | Win32.DigcfDeviceInterface);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return null;

        try
        {
            uint idx = 0;
            var iface = new Win32.SpDeviceInterfaceData { cbSize = Marshal.SizeOf<Win32.SpDeviceInterfaceData>() };

            while (Win32.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, idx++, ref iface))
            {
                Win32.SetupDiGetDeviceInterfaceDetail(set, ref iface, IntPtr.Zero, 0, out uint req, IntPtr.Zero);
                if (req == 0) continue;

                IntPtr detail = Marshal.AllocHGlobal((int)req);
                try
                {
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (!Win32.SetupDiGetDeviceInterfaceDetail(set, ref iface, detail, req, out _, IntPtr.Zero))
                        continue;

                    string path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4)) ?? "";
                    if (!path.Contains("vid_c687", StringComparison.OrdinalIgnoreCase) ||
                        !path.Contains("pid_b216", StringComparison.OrdinalIgnoreCase))
                        continue;

                    using var probe = Win32.CreateFile(
                        path, 0, Win32.FileShareRead | Win32.FileShareWrite,
                        IntPtr.Zero, Win32.OpenExisting, 0, IntPtr.Zero);
                    if (probe.IsInvalid) continue;

                    var attr = new Win32.HidAttributes { Size = Marshal.SizeOf<Win32.HidAttributes>() };
                    if (!Win32.HidD_GetAttributes(probe, ref attr)) continue;
                    if (attr.VendorID != VendorId || attr.ProductID != ProductId) continue;

                    if (Win32.HidD_GetPreparsedData(probe, out var ppd))
                    {
                        try
                        {
                            var caps = new Win32.HidpCaps();
                            if (Win32.HidP_GetCaps(ppd, ref caps) == Win32.HidpStatusSuccess &&
                                caps.UsagePage == ExpectedUsagePage &&
                                caps.Usage == ExpectedUsage)
                            {
                                return path;
                            }
                        }
                        finally
                        {
                            Win32.HidD_FreePreparsedData(ppd);
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(detail);
                }
            }
        }
        finally
        {
            Win32.SetupDiDestroyDeviceInfoList(set);
        }

        return null;
    }

    private static void WaitCancelable(int ms, CancellationToken token)
    {
        try { token.WaitHandle.WaitOne(ms); } catch { }
    }
}
