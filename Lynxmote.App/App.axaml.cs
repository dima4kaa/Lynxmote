using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Lynxmote.Core;

namespace Lynxmote.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var settings = desktop.Args?.Contains("--demo-only") == true ? AppSettings.OfflineDemo() : LoadSettings();
            L.English = settings.Language == "en"; // before any text is built
            var vm = new MainViewModel(settings, EventJournal.ForProfile(settings));
            RequestedThemeVariant = vm.Theme == "Light" ? ThemeVariant.Light : ThemeVariant.Dark;
            if (desktop.Args?.Contains("--demo") == true) vm.EnableDemo();
            var main = new MainWindow { DataContext = vm };
            desktop.MainWindow = main;
            Program.Instance?.Listen(openDemo => Dispatcher.UIThread.Post(() =>
            {
                if (openDemo) vm.EnableDemo();
                main.RestoreWindow();
            }));
            desktop.Exit += (_, _) => vm.Dispose();
        }
        base.OnFrameworkInitializationCompleted();
    }

    static AppSettings LoadSettings()
    {
        var dir = Path.GetDirectoryName(AppSettings.DefaultPath)!;
        AppSettings.AdoptFolder(Path.Combine(Path.GetDirectoryName(dir)!, "ProxMonitor"), dir);
        Log.Start(Path.Combine(dir, "lynxmote.log"));
        Log.Write("app", $"Lynxmote {typeof(App).Assembly.GetName().Version} started on {Environment.OSVersion}");
        return AppSettings.Load();
    }
}
