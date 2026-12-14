using Avalonia;
using System.Diagnostics;

namespace Lynxmote.App;

static class Program
{
    internal static DesktopInstance? Instance { get; private set; }
    internal static bool RestartRequested { get; set; }

    [STAThread]
    public static void Main(string[] args)
    {
        // A second launch should reveal the hidden window, not double the polls and warnings.
        if (OperatingSystem.IsWindows())
            Instance = new DesktopInstance(args.Contains("--demo-only") ? "Lynxmote.Demo" : "Lynxmote.Monitor");
        using (Instance)
        {
            if (Instance is { IsFirst: false })
            {
                Instance.Activate(args.Contains("--demo"));
                return;
            }
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }

        // Release the activation handles before restarting for a language change.
        if (RestartRequested && Environment.ProcessPath is { } exe)
        {
            var start = new ProcessStartInfo(exe);
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            Process.Start(start);
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}
