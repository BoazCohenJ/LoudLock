using System;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

namespace LoudLock;

internal static class Program
{
    private const string MutexName = @"Local\LoudLock-5e2b9c17";
    private const string ShowEventName = @"Local\LoudLock-5e2b9c17-show";

    public static string Version
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (Has(args, "--play-silence"))
            return SelfTest.PlaySilence(IntArg(args, "--play-silence", 3), FloatArg(args, "--force-level"));
        if (Has(args, "--self-test")) return WithConsole(() => RunSelfTest(args));
        if (Has(args, "--watch")) return WithConsole(SelfTest.Watch);
        if (Has(args, "--list")) return WithConsole(SelfTest.List);
        // Undocumented: plays a misbehaving program against a running LoudLock in live tests.
        if (Has(args, "--set-volume") || Has(args, "--get-volume"))
            return WithConsole(() => SelfTest.SetDefaultVolume(FloatArg(args, "--set-volume"), Option(args, "--mute")));
        if (Has(args, "--screenshots")) return WithConsole(() => Preview.Screenshots(Option(args, "--screenshots") ?? "."));
        if (Has(args, "--export-icons")) return WithConsole(() =>
        {
            Icons.Export(Option(args, "--export-icons") ?? ".");
            return 0;
        });
        if (Has(args, "--help") || Has(args, "-h") || Has(args, "/?")) return WithConsole(Help);

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        bool startHidden = Has(args, "--tray");

        using var mutex = new Mutex(true, MutexName, out bool firstInstance);
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        if (!firstInstance)
        {
            // Already running: bring up its window instead of starting a second copy.
            if (!startHidden) showEvent.Set();
            return 0;
        }

        var app = new TrayApp(startHidden);
        var listener = new Thread(() =>
        {
            try
            {
                while (showEvent.WaitOne()) app.ShowFromOtherInstance();
            }
            catch (ObjectDisposedException)
            {
            }
        }) { IsBackground = true };
        listener.Start();

        Application.Run(app);
        return 0;
    }

    private static int RunSelfTest(string[] args)
    {
        // Two copies correcting the same device would fight over it, so the tray copy pauses itself and starts this.
        if (!Has(args, "--from-tray"))
        {
            using var probe = new Mutex(false, MutexName, out bool createdNew);
            if (!createdNew)
            {
                Console.WriteLine("LoudLock is running in the tray. Use \"Run self-test\" in its menu (it pauses protection during the test), or exit it first.");
                return 3;
            }
        }
        return SelfTest.Run();
    }

    private static int Help()
    {
        Console.WriteLine($@"LoudLock {Version}: stops sudden volume jumps, caps loudness per device, and keeps app volumes where you left them.

  LoudLock.exe               Start in the tray and show the window
  LoudLock.exe --tray        Start in the tray only (used for starting with Windows)
  LoudLock.exe --self-test   Mute your default output, fake a jump to 100%, a level over a limit and an app that
                             restarts at 100%, and check LoudLock undoes each one. Puts your volume back after.
  LoudLock.exe --watch       Print every volume change and whether it looked like you or a program. Changes nothing.
  LoudLock.exe --list        List the devices and playing apps LoudLock sees, with levels and rules. Changes nothing.

Settings: {Settings.DefaultFilePath}
Activity log: {Settings.ActivityPath}");
        return 0;
    }

    /// <summary>Runs a command-line mode, printing to the console the exe was started from.</summary>
    private static int WithConsole(Func<int> run)
    {
        Native.AttachConsole(Native.AttachParentProcess);
        try
        {
            int code = run();
            Console.Out.Flush();
            return code;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Error: " + ex.Message);
            return 1;
        }
    }

    private static bool Has(string[] args, string name) => args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static string Option(string[] args, string name)
    {
        int i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static int IntArg(string[] args, string name, int fallback) =>
        int.TryParse(Option(args, name), out int v) && v > 0 ? v : fallback;

    private static float? FloatArg(string[] args, string name) =>
        float.TryParse(Option(args, name), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : null;
}
