using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Lynxmote.Core;

namespace Lynxmote.App;

public partial class SettingsWindow : Window
{
    readonly MainViewModel? _vm;
    readonly App _app = (App)Application.Current!;
    readonly ThemeVariant? _originalTheme;
    readonly string? _originalDesign;
    bool _saved;

    public SettingsWindow()
    {
        InitializeComponent();
        this.UseOwnTitleBar(this, captionButtons: false);
    }

    public SettingsWindow(MainViewModel vm, bool trayAvailable = true) : this()
    {
        _vm = vm;
        _originalTheme = _app.RequestedThemeVariant;
        _originalDesign = _app.CurrentDesign.Id;
        ConnectionsSection.IsVisible = LanguageSection.IsVisible = !vm.DemoOnly;
        DemoHint.IsVisible = vm.DemoOnly;
        (vm.Theme == "Light" ? LightChoice : DarkChoice).IsChecked = true;
        UpdateSamples(IsLight);
        (vm.Appearance switch { "Mint" => MintChoice, "Pixel" => PixelChoice, _ => GraphiteChoice }).IsChecked = true;
        foreach (var choice in new[] { GraphiteChoice, MintChoice, PixelChoice, LightChoice, DarkChoice })
            choice.IsCheckedChanged += Preview_Changed;
        CloseToTrayBox.IsChecked = vm.CloseToTray;
        NotificationsBox.IsChecked = vm.DesktopNotifications;
        CloseToTrayBox.IsEnabled = NotificationsBox.IsEnabled = trayAvailable;
        TrayHint.Text = L.T(trayAvailable
            ? "Для завершения работы выберите «Выход» в меню значка."
            : "Значок в трее недоступен. Закрытие окна завершит работу приложения.");
        LanguageBox.SelectedIndex = vm.Language == "en" ? 1 : 0;
        var t = vm.GlobalThresholds;
        (CpuBox.Value, TempBox.Value, DiskBox.Value) = ((decimal)t.CpuPct, (decimal)t.TempC, (decimal)t.DiskPct);
    }

    string SelectedDesign => MintChoice.IsChecked == true ? "Mint" : PixelChoice.IsChecked == true ? "Pixel" : "Graphite";
    bool IsLight => LightChoice.IsChecked == true;

    void UpdateSamples(bool light)
    {
        GraphiteChoice.Content = _app.Designs[0].Preview(light);
        MintChoice.Content = _app.Designs[1].Preview(light);
        PixelChoice.Content = _app.Designs[2].Preview(light);
    }

    void Preview_Changed(object? sender, RoutedEventArgs e)
    {
        // The previous radio button may still report IsChecked until this event returns.
        if (sender is not RadioButton { IsChecked: true } choice) return;
        if (choice == LightChoice || choice == DarkChoice)
        {
            _app.RequestedThemeVariant = choice == LightChoice ? ThemeVariant.Light : ThemeVariant.Dark;
            UpdateSamples(choice == LightChoice);
        }
        else _app.SetDesign(choice == MintChoice ? "Mint" : choice == PixelChoice ? "Pixel" : "Graphite");
    }

    protected override void OnClosed(EventArgs e)
    {
        if (!_saved && _originalDesign is not null)
        {
            _app.SetDesign(_originalDesign);
            _app.RequestedThemeVariant = _originalTheme;
        }
        base.OnClosed(e);
    }

    void Cancel_Click(object? sender, RoutedEventArgs e) => Close();

    void Language_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_vm is null) return;
        // Texts are built once at startup, so a switch needs a restart.
        RestartButton.IsVisible = LanguageHint.IsVisible = (LanguageBox.SelectedIndex == 1) != L.English;
    }

    void Restart_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is not { DemoOnly: false } || !Save()) return;
        Program.RestartRequested = true;
        (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    static readonly FilePickerFileType JsonFile = new(L.T("Список серверов")) { Patterns = ["*.json"] };

    async void Export_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is not { DemoOnly: false }) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = L.T("Экспорт списка серверов"), SuggestedFileName = "lynxmote-servers.json",
            DefaultExtension = "json", FileTypeChoices = [JsonFile],
        });
        if (file is null) return;
        await using (var stream = await file.OpenWriteAsync())
        await using (var writer = new StreamWriter(stream))
            await writer.WriteAsync(_vm.ExportServers());
        ListStatus.Text = L.F("Сохранено: {0}", file.Name);
    }

    async void Import_Click(object? sender, RoutedEventArgs e)
    {
        if (_vm is not { DemoOnly: false }) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = L.T("Импорт списка серверов"), FileTypeFilter = [JsonFile],
        });
        if (files.Count == 0) return;

        List<ServerEntry> entries;
        try
        {
            await using var stream = await files[0].OpenReadAsync();
            entries = ServerList.Import(await new StreamReader(stream).ReadToEndAsync());
        }
        catch (Exception ex) when (ex is FormatException or IOException)
        {
            ListStatus.Text = ex.Message;
            return;
        }

        // Each new server asks for its secret, which never travels in the file.
        var (added, skipped) = (0, 0);
        foreach (var entry in entries)
        {
            if (_vm.HasServer(entry) || await new ConnectWindow(entry).ShowDialog<NewServer?>(this) is not { } server)
            {
                skipped++;
                continue;
            }
            _vm.AddServer(server.Config, server.Secret);
            added++;
        }
        ListStatus.Text = L.F("Добавлено серверов: {0}", added) + (skipped > 0 ? L.F(", пропущено: {0}", skipped) : "");
    }

    void Save_Click(object? sender, RoutedEventArgs e)
    {
        if (Save()) Close();
    }

    bool Save()
    {
        if (_vm is null) return false;
        try
        {
            _vm.SavePreferences(Read(CpuBox, TempBox, DiskBox),
                CloseToTrayBox.IsChecked == true, NotificationsBox.IsChecked == true,
                SelectedDesign, IsLight ? "Light" : "Dark", LanguageBox.SelectedIndex == 1 ? "en" : "ru");
            _saved = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SaveError.Text = L.F("Не удалось сохранить настройки. {0}", ex.Message);
            SaveError.IsVisible = true;
            return false;
        }
    }

    /// <summary>Reads the boxes' text: NumericUpDown only commits typed digits on Enter or focus loss.</summary>
    public static Thresholds Read(NumericUpDown cpu, NumericUpDown temp, NumericUpDown disk)
    {
        static double Of(NumericUpDown b) =>
            (double)Math.Clamp(decimal.TryParse(b.Text, out var v) ? v : b.Value ?? b.Minimum, b.Minimum, b.Maximum);
        return new Thresholds(Of(cpu), Of(temp), Of(disk));
    }
}
