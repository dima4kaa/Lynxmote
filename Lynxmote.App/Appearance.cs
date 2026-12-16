using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Lynxmote.Core;

namespace Lynxmote.App;

// A design has two independent colour schemes. A terminal always uses its dark scheme.
internal sealed record Palette(string Bg, string Surface, string Line, string Text, string Muted, string Hover,
    string Selected, string AccentText, string Memory, string Disk, string FluentAccent)
{
    internal ResourceDictionary Resources(bool pixel) => new()
    {
        ["Bg"] = Brush.Parse(Bg), ["Surface"] = Brush.Parse(Surface), ["Line"] = Brush.Parse(Line),
        ["Text"] = Brush.Parse(Text), ["Muted"] = Brush.Parse(Muted), ["Hover"] = Brush.Parse(Hover),
        ["Selected"] = Brush.Parse(Selected), ["AccentText"] = Brush.Parse(AccentText),
        ["Memory"] = Brush.Parse(Memory), ["Disk"] = Brush.Parse(Disk),
        ["TableBackground"] = Brush.Parse(pixel ? Bg : Surface),
        ["SystemRegionColor"] = Color.Parse(Surface),
    };
}

internal sealed record AppearancePreview(string Title, Bitmap Logo, IBrush Background, IBrush Ink,
    IBrush Line, IBrush Cpu, IBrush Memory, IBrush Disk, CornerRadius Radius, double BarHeight, CornerRadius BarRadius);

internal sealed class Appearance(string id, string name, string file, string brand, string cursor,
    int radius, int barHeight, Palette light, Palette dark)
{
    internal static Appearance[] CreateAll() =>
    [
        new("Graphite", "Графит", "app.ico", "#6A87FF", "#93FFDB", 13, 5,
            new("#EAEAF0", "#F9F9FC", "#DADDE9", "#162036", "#5B657A", "#E9EBF4", "#E0E7FD", "#355CD1", "#169982", "#8270CB", "#4764DC"),
            new("#0E121C", "#171D2C", "#293246", "#F0F3FF", "#A3B0C9", "#222B40", "#273651", "#A5BAFF", "#78E3C9", "#AFA3FC", "#6A87FF")),
        new("Mint", "Мята", "mint.png", "#32D8BA", "#4EE5C9", 5, 3,
            new("#E8F0ED", "#F7FAF9", "#D5E0DC", "#142726", "#546E6B", "#DFEFEB", "#C2EDE4", "#006C5B", "#219982", "#278D95", "#067765"),
            new("#0B1016", "#131D25", "#25333E", "#E8F6F5", "#9BAEB7", "#1C3038", "#143D3D", "#4EE5C9", "#49CFBB", "#57ADB7", "#32D8BA")),
        new("Pixel", "Пиксель", "pixel.png", "#5C7CFA", "#91A7FF", 10, 4,
            new("#EFEAE0", "#F8F5EE", "#DAD3C7", "#272521", "#6F695E", "#EAE6DF", "#E2E4F2", "#3959D0", "#5C7CFA", "#5C7CFA", "#3959D0"),
            new("#0E0F13", "#15171C", "#282C34", "#EEF0F6", "#A1AABC", "#22252D", "#1D2742", "#91A7FF", "#5C7CFA", "#5C7CFA", "#5C7CFA")),
    ];

    public string Id => id;
    public Palette Dark => dark;
    public string Cursor => cursor;
    public string Brand => brand;
    bool Mint => Id == "Mint";
    CornerRadius BarRadius => new(Mint ? 0 : 3);
    readonly Uri _url = new($"avares://Lynxmote.App/Assets/{file}");
    Bitmap? _logo;
    WindowIcon? _icon;

    Bitmap Logo
    {
        get
        {
            if (_logo is not null) return _logo;
            using var stream = AssetLoader.Open(_url);
            return _logo = new Bitmap(stream);
        }
    }

    WindowIcon Icon
    {
        get
        {
            if (_icon is not null) return _icon;
            using var stream = AssetLoader.Open(_url);
            return _icon = new WindowIcon(stream);
        }
    }

    public AppearancePreview Preview(bool isLight)
    {
        var colors = isLight ? light : dark;
        return new(L.T(name), Logo, Brush.Parse(colors.Surface), Brush.Parse(colors.Text), Brush.Parse(colors.Line),
            Brush.Parse(brand), Brush.Parse(colors.Memory), Brush.Parse(colors.Disk), new(radius), barHeight, BarRadius);
    }

    public ResourceDictionary BuildResources(FluentTheme fluent)
    {
        var result = new ResourceDictionary
        {
            ["BrandImage"] = Logo, ["AppIcon"] = Icon, ["TerminalCursor"] = Brush.Parse(cursor),
            ["BrandInk"] = Brush.Parse(Mint ? "#0A2522" : "#FFFFFF"),
            ["ActionFill"] = Brush.Parse(Mint ? brand : Id == "Pixel" ? "#3B5DD6" : "#4764DC"),
            ["CardRadius"] = new CornerRadius(radius), ["PillRadius"] = new CornerRadius(Mint ? 4 : 10),
            ["ControlRadius"] = new CornerRadius(Mint ? 4 : Id == "Pixel" ? 6 : 8),
            ["BarHeight"] = (double)barHeight, ["BarRadius"] = BarRadius,
            ["MetricFont"] = Mint ? new FontFamily("Consolas, Cascadia Mono, DejaVu Sans Mono, Liberation Mono") : FontFamily.Default,
        };
        foreach (var (variant, colors) in new[] { (ThemeVariant.Light, light), (ThemeVariant.Dark, dark) })
        {
            result.ThemeDictionaries[variant] = colors.Resources(Id == "Pixel");
            fluent.Palettes[variant].Accent = Color.Parse(colors.FluentAccent);
        }
        return result;
    }
}
