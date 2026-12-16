using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Lynxmote.Core;

namespace Lynxmote.App;

public partial class App : Application
{
    internal Appearance[] Designs { get; } = Appearance.CreateAll();
    internal Appearance CurrentDesign { get; private set; } = null!;
    internal event Action<Appearance>? DesignChanged;
    internal SolidColorBrush BrandBrush { get; } = new();
    int _designIndex;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Resources["Brand"] = BrandBrush;
        _designIndex = Resources.MergedDictionaries.Count;
        SetDesign(null);
    }

    internal void SetDesign(string? id)
    {
        var design = Designs.FirstOrDefault(d => d.Id == id) ?? Designs[0];
        if (design == CurrentDesign) return;
        var resources = design.BuildResources(Styles.OfType<FluentTheme>().Single());
        BrandBrush.Color = Color.Parse(design.Brand);
        if (CurrentDesign is null) Resources.MergedDictionaries.Add(resources);
        else Resources.MergedDictionaries[_designIndex] = resources;
        CurrentDesign = design;
        DesignChanged?.Invoke(design);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var settings = desktop.Args?.Contains("--demo-only") == true ? AppSettings.OfflineDemo() : LoadSettings();
            L.English = settings.Language == "en"; // before any text is built
            var vm = new MainViewModel(settings, EventJournal.ForProfile(settings));
            SetDesign(vm.Appearance);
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
