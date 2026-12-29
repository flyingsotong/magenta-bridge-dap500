namespace Dap500Bridge.Core;

/// <summary>
/// 12-bit hardware LED bitmask for WingFlex DAP 500 Feature Report 0x02
/// (bytes 1..2, LSB-first).
/// </summary>
[Flags]
public enum DapLed : ushort
{
    None = 0,
    Apr  = 1 << 0,
    Nav  = 1 << 1,
    Trk  = 1 << 2,
    Hdg  = 1 << 3,
    Ap   = 1 << 4,
    Fd   = 1 << 5,
    Lvl  = 1 << 6,
    Yd   = 1 << 7,
    Ias  = 1 << 8,
    Vnav = 1 << 9,
    Vs   = 1 << 10,
    Alt  = 1 << 11,
    All  = 0x0FFF,
}

/// <summary>
/// Canonical control names for all 20 HID inputs on the WingFlex DAP 500
/// (VID 0xC687, PID 0xB216, Report ID 0x01, Usage Page 0x09, Usage 1..20).
/// </summary>
public static class DapControls
{
    public static readonly IReadOnlyDictionary<int, string> ButtonNames = new Dictionary<int, string>
    {
        // Rotary encoders & pitch wheel (bits 0..1, 3..4, 5..6)
        [1]  = "HDG_DEC",
        [2]  = "HDG_INC",
        [3]  = "HDG_PUSH",
        [4]  = "NOSE_DOWN",
        [5]  = "NOSE_UP",
        [6]  = "ALT_DEC",
        [7]  = "ALT_INC",
        [8]  = "ALT_PUSH",

        // 12 illuminated autopilot mode buttons (bits 8..19)
        [9]  = "HDG",
        [10] = "APR",
        [11] = "NAV",
        [12] = "TRK",
        [13] = "AP",
        [14] = "FD",
        [15] = "LVL",
        [16] = "YD",
        [17] = "IAS",
        [18] = "VNAV",
        [19] = "VS",
        [20] = "ALT",
    };

    public static string NameOf(int buttonId) =>
        ButtonNames.TryGetValue(buttonId, out var name) ? name : $"BTN_{buttonId}";
}
