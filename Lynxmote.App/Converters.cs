using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Styling;
using Lynxmote.Core;

namespace Lynxmote.App;

public static class Converters
{
    static readonly IBrush Green = new SolidColorBrush(Color.Parse("#22C55E"));
    static readonly IBrush Amber = new SolidColorBrush(Color.Parse("#F59E0B"));
    static readonly IBrush Red = new SolidColorBrush(Color.Parse("#EF4444"));
    static IBrush Accent => Application.Current is App app ? app.BrandBrush : Brushes.RoyalBlue;
    static readonly IBrush Gray = new SolidColorBrush(Color.Parse("#8A90A0"));

    public static readonly FuncValueConverter<bool, IBrush> StatusBrush = new(ok => ok ? Green : Red);

    const double HighLoadPct = 70;
    public static readonly FuncValueConverter<double?, bool> HighLoad = new(pct => pct >= HighLoadPct);
    public static readonly FuncValueConverter<double?, IBrush> LoadBrush =
        new(pct => pct is null ? Gray : pct >= 90 ? Red : pct >= HighLoadPct ? Amber : Accent);

    // Text needs more contrast on light surfaces than a small status dot does.
    public static readonly FuncMultiValueConverter<object, IBrush> TempBrush = new(values =>
    {
        var key = values.FirstOrDefault() switch
        {
            double t when t >= 80 => "CriticalText",
            double t when t >= 65 => "WarningText",
            double => "HealthyText",
            _ => "Muted",
        };
        return Application.Current?.FindResource(values.LastOrDefault() as ThemeVariant, key) as IBrush ?? Gray;
    });

    public static readonly FuncValueConverter<Severity, IBrush> SeverityBrush = new(s => s switch
    {
        Severity.Critical => Red,
        Severity.Warning => Amber,
        _ => Accent,
    });

    // Keep healthy rows neutral. The pill carries the status, so incidents stand out.
    static readonly IBrush DangerTint = new SolidColorBrush(Color.Parse("#24EF4444"));
    static readonly IBrush OffTint = new SolidColorBrush(Color.Parse("#1AFFB440"));

    public static readonly FuncValueConverter<Health, IBrush?> HealthTint = new(h => h switch
    {
        Health.Danger => DangerTint,
        Health.Off => OffTint,
        _ => null,
    });

    // Status pills: same hues as the row tints, a step stronger.
    static readonly IBrush OkPill = new SolidColorBrush(Color.Parse("#2432C882"));
    static readonly IBrush DangerPill = new SolidColorBrush(Color.Parse("#40EF4444"));
    static readonly IBrush OffPill = new SolidColorBrush(Color.Parse("#30FFB440"));
    static readonly IBrush UnknownPill = new SolidColorBrush(Color.Parse("#338A90A0"));

    public static readonly FuncValueConverter<Health, IBrush> HealthPill = new(h => h switch
    {
        Health.Ok => OkPill,
        Health.Danger => DangerPill,
        Health.Off => OffPill,
        _ => UnknownPill,
    });

    public static readonly FuncValueConverter<Health, IBrush> HealthDot = new(h => h switch
    {
        Health.Ok => Green,
        Health.Danger => Red,
        Health.Off => Amber,
        _ => Gray,
    });

    public static readonly FuncValueConverter<bool, double> StaleOpacity = new(stale => stale ? 0.45 : 1);
}
