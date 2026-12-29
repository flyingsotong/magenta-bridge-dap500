using Dap500Bridge.Core;
using Dap500Bridge.Native;

namespace Dap500Bridge;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Log.Init();

        if (args.Any(a => a.Equals("--probe", StringComparison.OrdinalIgnoreCase)))
            return RunProbe(args);

        if (args.Any(a => a.Equals("--test-leds", StringComparison.OrdinalIgnoreCase)))
            return RunLedTest();

        using var mutex = new Mutex(true, "Local\\Magenta_DAP500_Bridge", out bool isNew);
        if (!isNew)
        {
            Log.Info("Another instance is already running; exiting.");
            return 0;
        }

        ApplicationConfiguration.Initialize();

        var profilesDir = Path.Combine(AppContext.BaseDirectory, "profiles");
        using var app = new TrayApp(profilesDir);
        Application.Run(app);
        return 0;
    }

    private static int RunProbe(string[] args)
    {
        Win32.AttachConsole(-1);
        int seconds = 15;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--seconds", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], out int s) && s > 0)
                seconds = s;
        }

        Console.WriteLine($"DAP500 HID Probe — listening for {seconds}s (press buttons or turn knobs)...");
        using var hid = new Dap500Hid();
        hid.ConnectionChanged += ok =>
            Console.WriteLine(ok ? $"[CONNECTED] {hid.DeviceName}" : "[DISCONNECTED]");
        hid.ButtonPressed += (id, name) =>
            Console.WriteLine($"  PRESS   #{id,2}  {name}");
        hid.ButtonReleased += (id, name) =>
            Console.WriteLine($"  RELEASE #{id,2}  {name}");

        hid.Start();
        Thread.Sleep(seconds * 1000);
        Console.WriteLine("Probe finished.");
        return 0;
    }

    private static int RunLedTest()
    {
        Win32.AttachConsole(-1);
        Console.WriteLine("DAP500 LED Test — sweeping all 12 LEDs and backlight...");
        using var hid = new Dap500Hid();
        var connected = new ManualResetEventSlim(false);
        hid.ConnectionChanged += ok => { if (ok) connected.Set(); };
        hid.Start();

        if (!connected.Wait(3000))
        {
            Console.WriteLine("WingFlex DAP500 not detected.");
            return 1;
        }

        Console.WriteLine($"Connected: {hid.DeviceName}");
        bool okAll = hid.SetLeds(DapLed.All, 200, force: true);
        Console.WriteLine($"SetLeds(All, 200) -> {okAll}");
        Thread.Sleep(1200);
        bool okOff = hid.SetLeds(DapLed.None, 35, force: true);
        Console.WriteLine($"SetLeds(None, 35) -> {okOff}");
        return okAll && okOff ? 0 : 2;
    }
}
