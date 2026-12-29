using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Dap500Bridge.Core;

namespace Dap500Bridge.Native;

public readonly record struct AutopilotTelemetry(
    bool ApMaster,
    bool FlightDirector,
    bool HeadingLock,
    bool NavLock,
    bool ApproachHold,
    bool BackcourseHold,
    bool WingLeveler,
    bool YawDamper,
    bool FlcActive,
    bool AirspeedHold,
    bool AltitudeLock,
    bool VerticalHold,
    bool GlideslopeHold,
    bool MasterBattery,
    bool AvionicsMaster,
    bool PanelLightsOn)
{
    public DapLed ToLedMask()
    {
        var mask = DapLed.None;
        if (ApMaster) mask |= DapLed.Ap;
        if (FlightDirector) mask |= DapLed.Fd;
        if (HeadingLock) mask |= DapLed.Hdg;
        if (NavLock) mask |= DapLed.Nav;
        if (ApproachHold) mask |= DapLed.Apr;
        if (BackcourseHold) mask |= DapLed.Trk;
        if (WingLeveler) mask |= DapLed.Lvl;
        if (YawDamper) mask |= DapLed.Yd;
        if (FlcActive || AirspeedHold) mask |= DapLed.Ias;
        if (AltitudeLock) mask |= DapLed.Alt;
        if (VerticalHold) mask |= DapLed.Vs;
        if (GlideslopeHold) mask |= DapLed.Vnav;
        return mask;
    }

    public bool IsAvionicsPowered => MasterBattery || AvionicsMaster || PanelLightsOn;
}

/// <summary>
/// Lightweight MSFS SimConnect client with automatic reconnect, aircraft detection
/// (TITLE + ATC MODEL), K-event caching, live autopilot LED/backlight telemetry,
/// flight-state telemetry (heading/altitude for sync), and CommBus H-event dispatch
/// via the shared MagentaBridgeModule.wasm.
/// </summary>
public sealed class SimConnectApi : IDisposable
{
    private const uint ObjectIdUser = 0;
    private const uint PeriodVisualFrame = 2;
    private const uint PeriodSecond = 4;
    private const uint DataRequestFlagChanged = 1;
    private const uint EventFlagGroupIdIsPriority = 0x10;
    private const uint Unused = 0xFFFFFFFF;
    private const uint DatatypeFloat64 = 4;
    private const uint DatatypeString256 = 9;
    private const uint CommBusBroadcastToWasm = 1 << 1;

    private const uint DefineAircraftInfo = 1;
    private const uint RequestAircraftInfo = 1;
    private const uint DefineFlightState = 2;
    private const uint RequestFlightState = 2;
    private const uint DefineAutopilotState = 3;
    private const uint RequestAutopilotState = 3;

    private const int AutopilotDoubleCount = 16;

    private const uint RecvIdQuit = 3;
    private const uint RecvIdSimObjectData = 8;

    private IntPtr _module;
    private IntPtr _handle;

    private OpenDelegate? _open;
    private CloseDelegate? _close;
    private MapDelegate? _map;
    private TransmitDelegate? _transmit;
    private AddToDefinitionDelegate? _addToDefinition;
    private RequestDataDelegate? _requestData;
    private CallDispatchDelegate? _callDispatch;
    private CallCommBusEventDelegate? _callCommBusEvent;

    private readonly DispatchCallback _dispatchCallback;
    private readonly CancellationTokenSource _cts = new();
    private Thread? _thread;

    private readonly ConcurrentDictionary<string, uint> _mappedEvents = new(StringComparer.OrdinalIgnoreCase);
    private uint _nextEventId = 100;

    private string _aircraftTitle = "";
    private string _aircraftModel = "";
    private double _headingMagDeg;
    private double _indicatedAltFt;
    private AutopilotTelemetry _apState;
    private volatile bool _connected;

    public bool Connected => _connected;
    public string AircraftTitle => _aircraftTitle;
    public string AircraftModel => _aircraftModel;
    public double HeadingMagDeg => _headingMagDeg;
    public double IndicatedAltFt => _indicatedAltFt;
    public AutopilotTelemetry AutopilotState => _apState;
    public string ClientVersion { get; private set; } = "";
    public bool SupportsCommBus => _callCommBusEvent != null;

    public event Action<bool>? ConnectionChanged;
    public event Action<string, string>? AircraftChanged;
    public event Action<AutopilotTelemetry>? AutopilotStateChanged;

    public SimConnectApi()
    {
        _dispatchCallback = new DispatchCallback(OnDispatch);
    }

    public void Start()
    {
        if (_thread != null) return;
        _thread = new Thread(SimLoop)
        {
            Name = "DAP500-SimConnect",
            IsBackground = true
        };
        _thread.Start();
    }

    public void Dispose()
    {
        _cts.Cancel();
        _thread?.Join(1500);
        CloseInternal();
        if (_module != IntPtr.Zero)
        {
            try { NativeLibrary.Free(_module); } catch { }
            _module = IntPtr.Zero;
        }
        _cts.Dispose();
    }

    public bool SendKEvent(string eventName, uint data = 0)
    {
        if (!_connected || _handle == IntPtr.Zero || _transmit == null || _map == null) return false;
        if (string.IsNullOrWhiteSpace(eventName)) return false;

        uint id = _mappedEvents.GetOrAdd(eventName, name =>
        {
            uint newId = Interlocked.Increment(ref _nextEventId);
            int hr = _map(_handle, newId, name);
            if (hr != 0) Log.Warn($"MapClientEventToSimEvent({name}) hr=0x{hr:X8}");
            return newId;
        });

        int res = _transmit(_handle, ObjectIdUser, id, data, 1, EventFlagGroupIdIsPriority);
        if (res != 0)
        {
            Log.Warn($"TransmitClientEvent({eventName}, {data}) hr=0x{res:X8}");
            return false;
        }
        return true;
    }

    public bool SendHEvent(string eventName)
    {
        if (!_connected || _handle == IntPtr.Zero || _callCommBusEvent == null) return false;
        if (string.IsNullOrWhiteSpace(eventName)) return false;

        var bytes = Encoding.UTF8.GetBytes(eventName);
        int hr = _callCommBusEvent(_handle, ModuleInstaller.CommBusChannel, CommBusBroadcastToWasm, (uint)bytes.Length, bytes);
        return hr == 0;
    }

    private void SimLoop()
    {
        var token = _cts.Token;

        while (!token.IsCancellationRequested)
        {
            if (_module == IntPtr.Zero && !TryLoadClient())
            {
                WaitCancelable(5000, token);
                continue;
            }

            if (!TryOpen())
            {
                WaitCancelable(3000, token);
                continue;
            }

            try
            {
                // 1. Aircraft TITLE and ATC MODEL (1 Hz)
                _addToDefinition?.Invoke(_handle, DefineAircraftInfo, "TITLE", "", DatatypeString256, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAircraftInfo, "ATC MODEL", "", DatatypeString256, 0f, Unused);
                _requestData?.Invoke(_handle, RequestAircraftInfo, DefineAircraftInfo, ObjectIdUser, PeriodSecond, 0, 0, 0, 0);

                // 2. Heading & Altitude for universal HDG/ALT sync (1 Hz)
                _addToDefinition?.Invoke(_handle, DefineFlightState, "PLANE HEADING DEGREES MAGNETIC", "degrees", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineFlightState, "INDICATED ALTITUDE", "feet", DatatypeFloat64, 0f, Unused);
                _requestData?.Invoke(_handle, RequestFlightState, DefineFlightState, ObjectIdUser, PeriodSecond, 0, 0, 0, 0);

                // 3. Live Autopilot Mode LEDs & Power/Backlight (instant on change)
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "AUTOPILOT MASTER", "Bool", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "AUTOPILOT FLIGHT DIRECTOR ACTIVE", "Bool", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "AUTOPILOT HEADING LOCK", "Bool", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "AUTOPILOT NAV1 LOCK", "Bool", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "AUTOPILOT APPROACH HOLD", "Bool", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "AUTOPILOT BACKCOURSE HOLD", "Bool", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "AUTOPILOT WING LEVELER", "Bool", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "AUTOPILOT YAW DAMPER", "Bool", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "AUTOPILOT FLIGHT LEVEL CHANGE", "Bool", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "AUTOPILOT AIRSPEED HOLD", "Bool", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "AUTOPILOT ALTITUDE LOCK", "Bool", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "AUTOPILOT VERTICAL HOLD", "Bool", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "AUTOPILOT GLIDESLOPE HOLD", "Bool", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "ELECTRICAL MASTER BATTERY", "Bool", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "AVIONICS MASTER SWITCH", "Bool", DatatypeFloat64, 0f, Unused);
                _addToDefinition?.Invoke(_handle, DefineAutopilotState, "LIGHT PANEL ON", "Bool", DatatypeFloat64, 0f, Unused);
                _requestData?.Invoke(_handle, RequestAutopilotState, DefineAutopilotState, ObjectIdUser, PeriodVisualFrame, DataRequestFlagChanged, 0, 0, 0);

                while (!token.IsCancellationRequested && _connected)
                {
                    int hr = _callDispatch!(_handle, _dispatchCallback, IntPtr.Zero);
                    if (hr != 0)
                    {
                        Log.Info($"SimConnect dispatch ended (hr=0x{hr:X8})");
                        break;
                    }
                    Thread.Sleep(20);
                }
            }
            catch (Exception ex)
            {
                Log.Error("SimConnect loop error", ex);
            }
            finally
            {
                CloseInternal();
            }

            WaitCancelable(2000, token);
        }
    }

    private bool TryLoadClient()
    {
        foreach (var candidate in CandidateClientPaths())
        {
            if (!File.Exists(candidate)) continue;
            var mod = Win32.LoadLibraryEx(candidate, IntPtr.Zero, Win32.LoadWithAlteredSearchPath);
            if (mod == IntPtr.Zero) continue;

            try
            {
                _module = mod;
                _open = Bind<OpenDelegate>("SimConnect_Open");
                _close = Bind<CloseDelegate>("SimConnect_Close");
                _map = Bind<MapDelegate>("SimConnect_MapClientEventToSimEvent");
                _transmit = Bind<TransmitDelegate>("SimConnect_TransmitClientEvent");
                _addToDefinition = Bind<AddToDefinitionDelegate>("SimConnect_AddToDataDefinition");
                _requestData = Bind<RequestDataDelegate>("SimConnect_RequestDataOnSimObject");
                _callDispatch = Bind<CallDispatchDelegate>("SimConnect_CallDispatch");
                _callCommBusEvent = TryBind<CallCommBusEventDelegate>("SimConnect_CallCommBusEvent");

                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(candidate);
                    ClientVersion = string.IsNullOrWhiteSpace(vi.FileVersion) ? "unknown" : vi.FileVersion!;
                }
                catch { ClientVersion = "unknown"; }

                Log.Info($"Loaded SimConnect client: {candidate} ({ClientVersion}) CommBus={SupportsCommBus}");
                return true;
            }
            catch
            {
                try { NativeLibrary.Free(mod); } catch { }
                _module = IntPtr.Zero;
            }
        }

        Log.Warn("No SimConnect client DLL found yet");
        return false;
    }

    private bool TryOpen()
    {
        if (_open == null) return false;
        int hr = _open(out var handle, "Magenta DAP500", IntPtr.Zero, 0, IntPtr.Zero, 0);
        if (hr != 0 || handle == IntPtr.Zero) return false;

        _handle = handle;
        _mappedEvents.Clear();
        _aircraftTitle = "";
        _aircraftModel = "";
        _apState = default;
        _connected = true;
        Log.Info("SimConnect connected to MSFS");
        ConnectionChanged?.Invoke(true);
        return true;
    }

    private void CloseInternal()
    {
        bool wasConnected = _connected;
        _connected = false;
        if (_handle != IntPtr.Zero)
        {
            try { _close?.Invoke(_handle); } catch { }
            _handle = IntPtr.Zero;
        }
        _mappedEvents.Clear();
        _aircraftTitle = "";
        _aircraftModel = "";
        _apState = default;
        if (wasConnected)
        {
            Log.Info("SimConnect disconnected");
            AutopilotStateChanged?.Invoke(default);
            ConnectionChanged?.Invoke(false);
        }
    }

    private void OnDispatch(IntPtr pData, uint cbData, IntPtr context)
    {
        try
        {
            if (pData == IntPtr.Zero || cbData < 12) return;
            uint recvId = (uint)Marshal.ReadInt32(pData, 8);

            if (recvId == RecvIdQuit)
            {
                _connected = false;
                return;
            }

            if (recvId == RecvIdSimObjectData && cbData >= 40 + 16)
            {
                uint defineId = (uint)Marshal.ReadInt32(pData, 20);
                if (defineId == DefineFlightState && cbData >= 40 + 16)
                {
                    var stateBytes = new byte[16];
                    Marshal.Copy(pData + 40, stateBytes, 0, 16);
                    _headingMagDeg = BitConverter.ToDouble(stateBytes, 0);
                    _indicatedAltFt = BitConverter.ToDouble(stateBytes, 8);
                    return;
                }
                if (defineId == DefineAutopilotState && cbData >= 40 + AutopilotDoubleCount * 8)
                {
                    var raw = new byte[AutopilotDoubleCount * 8];
                    Marshal.Copy(pData + 40, raw, 0, raw.Length);
                    static bool B(byte[] b, int idx) => BitConverter.ToDouble(b, idx * 8) > 0.5;

                    var next = new AutopilotTelemetry(
                        ApMaster:       B(raw, 0),
                        FlightDirector: B(raw, 1),
                        HeadingLock:    B(raw, 2),
                        NavLock:        B(raw, 3),
                        ApproachHold:   B(raw, 4),
                        BackcourseHold: B(raw, 5),
                        WingLeveler:    B(raw, 6),
                        YawDamper:      B(raw, 7),
                        FlcActive:      B(raw, 8),
                        AirspeedHold:   B(raw, 9),
                        AltitudeLock:   B(raw, 10),
                        VerticalHold:   B(raw, 11),
                        GlideslopeHold: B(raw, 12),
                        MasterBattery:  B(raw, 13),
                        AvionicsMaster: B(raw, 14),
                        PanelLightsOn:  B(raw, 15));

                    if (next != _apState)
                    {
                        _apState = next;
                        AutopilotStateChanged?.Invoke(next);
                    }
                    return;
                }
                if (defineId == DefineAircraftInfo && cbData >= 40 + 512)
                {
                    var payload = new byte[512];
                    Marshal.Copy(pData + 40, payload, 0, 512);
                    string title = ReadAnsiZ(payload, 0, 256);
                    string model = ReadAnsiZ(payload, 256, 256);

                    if (!string.Equals(title, _aircraftTitle, StringComparison.Ordinal) ||
                        !string.Equals(model, _aircraftModel, StringComparison.Ordinal))
                    {
                        _aircraftTitle = title;
                        _aircraftModel = model;
                        Log.Info($"Aircraft detected: Title=\"{title}\" Model=\"{model}\"");
                        AircraftChanged?.Invoke(title, model);
                    }
                }
                return;
            }
        }
        catch (Exception ex)
        {
            Log.Error("SimConnect OnDispatch error", ex);
        }
    }

    private static string ReadAnsiZ(byte[] data, int offset, int maxLen)
    {
        int len = 0;
        while (len < maxLen && offset + len < data.Length && data[offset + len] != 0) len++;
        return Encoding.ASCII.GetString(data, offset, len).Trim();
    }

    private static IReadOnlyList<string> CandidateClientPaths()
    {
        var list = new List<string>();
        list.AddRange(ClientsIn(AppContext.BaseDirectory));

        var sdk = Environment.GetEnvironmentVariable("MSFS_SDK") ?? "";
        if (sdk.Length > 0) list.Add(Path.Combine(sdk, "SimConnect SDK", "lib", "SimConnect.dll"));

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                foreach (var folder in new[] { "Xbox", "XboxGames" })
                {
                    var root = Path.Combine(drive.RootDirectory.FullName, folder);
                    if (!Directory.Exists(root)) continue;
                    foreach (var sim in new[] { "Microsoft Flight Simulator 2024", "Microsoft Flight Simulator" })
                        list.AddRange(ClientsIn(Path.Combine(root, sim, "Content")));
                }
            }
            catch { }
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        foreach (var root in new[]
        {
            Path.Combine(local, "Packages", "Microsoft.Limitless_8wekyb3d8bbwe", "LocalCache"),
            Path.Combine(local, "Packages", "Microsoft.FlightSimulator_8wekyb3d8bbwe", "LocalCache"),
            Path.Combine(roaming, "Microsoft Flight Simulator 2024"),
            Path.Combine(roaming, "Microsoft Flight Simulator"),
        })
        {
            list.AddRange(ClientsIn(root));
        }

        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<string> ClientsIn(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return Array.Empty<string>();
            return Directory.GetFiles(folder, "SimConnect*.dll")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToList();
        }
        catch { return Array.Empty<string>(); }
    }

    private T Bind<T>(string export) where T : Delegate
    {
        if (!NativeLibrary.TryGetExport(_module, export, out var addr) || addr == IntPtr.Zero)
            throw new MissingMethodException($"export {export} not found");
        return Marshal.GetDelegateForFunctionPointer<T>(addr);
    }

    private T? TryBind<T>(string export) where T : Delegate
    {
        if (!NativeLibrary.TryGetExport(_module, export, out var addr) || addr == IntPtr.Zero) return null;
        return Marshal.GetDelegateForFunctionPointer<T>(addr);
    }

    private static void WaitCancelable(int ms, CancellationToken token)
    {
        try { token.WaitHandle.WaitOne(ms); } catch { }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void DispatchCallback(IntPtr pData, uint cbData, IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi, BestFitMapping = false)]
    private delegate int OpenDelegate(out IntPtr handle, string name, IntPtr hWnd, uint userEventWin32, IntPtr hEventHandle, uint configIndex);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CloseDelegate(IntPtr handle);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi, BestFitMapping = false)]
    private delegate int MapDelegate(IntPtr handle, uint eventId, string eventName);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int TransmitDelegate(IntPtr handle, uint objectId, uint eventId, uint data, uint groupId, uint flags);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi, BestFitMapping = false)]
    private delegate int AddToDefinitionDelegate(IntPtr handle, uint defineId, string datumName, string unitsName, uint datatype, float epsilon, uint datumId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RequestDataDelegate(IntPtr handle, uint requestId, uint defineId, uint objectId, uint period, uint flags, uint origin, uint interval, uint limit);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CallDispatchDelegate(IntPtr handle, DispatchCallback callback, IntPtr context);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi, BestFitMapping = false)]
    private delegate int CallCommBusEventDelegate(IntPtr handle, string eventName, uint broadcastTo, uint size, byte[] data);
}
