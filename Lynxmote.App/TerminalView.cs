using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Lynxmote.Core;
using XTerm;
using XTerm.Buffer;
using XTerm.Common;
using XTerm.Options;
using SelectionMode = XTerm.Selection.SelectionMode;
using XKey = XTerm.Input.Key;
using XMods = XTerm.Input.KeyModifiers;
using XMouse = XTerm.Input.MouseButton;
using XEvent = XTerm.Input.MouseEventType;

namespace Lynxmote.App;

/// <summary>Native Avalonia grid. XTerm owns the VT parser, UTF-8 decoder, scrollback and alternate screen.</summary>
public sealed class TerminalView : Control, IDisposable
{
    const double FontSize = 15;
    static readonly FontFamily Family = new("Consolas, Cascadia Mono, DejaVu Sans Mono, Liberation Mono");
    readonly SolidColorBrush _caret = new();
    readonly SolidColorBrush _caretFill = new();
    int _selection;
    readonly Terminal _screen = new(new TerminalOptions
    {
        TermName = "xterm-256color", Scrollback = 5000,
        ClipboardReadEnabled = false, ClipboardWriteEnabled = false, AllowPasteControls = false,
        SixelEnabled = false, KittyGraphicsEnabled = false, ITerm2ImagesEnabled = false,
        KittyKeyboardEnabled = false, KittyNotificationsEnabled = false, PointerShapesEnabled = false,
    });
    readonly double _cellWidth, _cellHeight;
    readonly Dictionary<int, IBrush> _brushes = [];
    bool _selecting, _disposed;

    public event Action<string>? Input;
    public event Action<TerminalSize>? Resized;
    public event Action<string>? Error;
    public TerminalSize GridSize => new((uint)_screen.Cols, (uint)_screen.Rows,
        (uint)(_cellWidth * _screen.Cols), (uint)(_cellHeight * _screen.Rows));

    public TerminalView()
    {
        if (Application.Current is App app)
        {
            ApplyDesign(app.CurrentDesign);
            app.DesignChanged += ApplyDesign;
        }
        else ApplyDesign(Appearance.CreateAll()[0]);
        Focusable = ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Ibeam);
        var m = Text("M", Brushes.White, default);
        _cellWidth = m.Width;
        _cellHeight = Math.Ceiling(m.Height) + 2;
        _screen.Options.CellWidthPixels = (int)Math.Round(_cellWidth);
        _screen.Options.CellHeightPixels = (int)_cellHeight;
        _screen.DataReceived += (_, e) => Input?.Invoke(e.Data);
        SizeChanged += (_, _) => ResizeGrid();
        GotFocus += (_, _) => FocusChanged(true);
        LostFocus += (_, _) => FocusChanged(false);
    }

    // Recolour the existing buffer without resetting the parser, scrollback or SSH channel.
    void ApplyDesign(Appearance design)
    {
        var colors = design.Dark;
        var theme = new ThemeOptions
        {
            Background = colors.Bg, Foreground = colors.Text, Cursor = design.Cursor,
            Red = "#F87171", Green = design.Id == "Mint" ? "#4EE5C9" : "#78E3C9",
            Yellow = "#FFB440", Blue = "#88A4FF", Magenta = "#C4A5FF", Cyan = "#63D9E8", BrightBlack = colors.Muted,
        };
        _screen.Options.Theme = theme;
        _screen.Colors.ApplyTheme(theme);
        _caret.Color = Color.Parse(design.Cursor);
        _caretFill.Color = Color.FromArgb(0x55, _caret.Color.R, _caret.Color.G, _caret.Color.B);
        _selection = design.Id == "Mint" ? 0x12605D : 0x354977;
        InvalidateVisual();
    }

    void FocusChanged(bool focused)
    {
        if (_disposed) return;
        var report = _screen.GenerateFocusEvent(focused);
        if (!string.IsNullOrEmpty(report)) Input?.Invoke(report);
        InvalidateVisual();
    }

    void ResizeGrid()
    {
        if (_disposed || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var cols = Math.Max(2, (int)(Bounds.Width / _cellWidth));
        var rows = Math.Max(2, (int)(Bounds.Height / _cellHeight));
        if (cols == _screen.Cols && rows == _screen.Rows) return;
        _screen.Resize(cols, rows);
        Resized?.Invoke(GridSize);
        InvalidateVisual();
    }

    public void Feed(ReadOnlyMemory<byte> data)
    {
        if (_disposed) return;
        _screen.Write(data.Span);
        InvalidateVisual();
    }

    public void Send(string text)
    {
        if (_disposed || string.IsNullOrEmpty(text)) return;
        _screen.Selection.ClearSelection();
        _screen.ScrollToBottom();
        Input?.Invoke(text);
        InvalidateVisual();
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.Text))
        {
            Send(e.Text);
            e.Handled = true;
        }
    }

    static XMods Modifiers(KeyModifiers mods) =>
        (mods.HasFlag(KeyModifiers.Control) ? XMods.Control : 0) |
        (mods.HasFlag(KeyModifiers.Shift) ? XMods.Shift : 0) |
        (mods.HasFlag(KeyModifiers.Alt) ? XMods.Alt : 0);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_disposed) return;
        var mods = Modifiers(e.KeyModifiers);
        e.Handled = true;
        if (mods == (XMods.Control | XMods.Shift) && e.Key is Key.C or Key.V)
        {
            _ = ClipboardAsync(e.Key == Key.C);
            return;
        }
        if (mods == XMods.Shift && e.Key is Key.PageUp or Key.PageDown && !_screen.IsAlternateBufferActive)
        {
            _screen.ScrollLines((e.Key == Key.PageUp ? -1 : 1) * (_screen.Rows - 1));
            InvalidateVisual();
            return;
        }
        XKey? key = e.Key switch
        {
            Key.Enter => XKey.Enter, Key.Escape => XKey.Escape, Key.Tab => XKey.Tab, Key.Back => XKey.Backspace,
            Key.Left => XKey.LeftArrow, Key.Right => XKey.RightArrow, Key.Up => XKey.UpArrow, Key.Down => XKey.DownArrow,
            Key.Home => XKey.Home, Key.End => XKey.End, Key.Insert => XKey.Insert, Key.Delete => XKey.Delete,
            Key.PageUp => XKey.PageUp, Key.PageDown => XKey.PageDown,
            >= Key.F1 and <= Key.F20 => XKey.F1 + (e.Key - Key.F1),
            _ => null,
        };
        if (key is { } special) Send(_screen.GenerateKeyInput(special, mods));
        else if (mods.HasFlag(XMods.Control) && !mods.HasFlag(XMods.Alt) && e.Key == Key.Space)
            Send("\0");
        else if (mods is XMods.Control or XMods.Alt or (XMods.Control | XMods.Shift) && e.Key is >= Key.A and <= Key.Z)
            Send(_screen.GenerateCharInput((char)('a' + e.Key - Key.A), mods));
        else if (mods == XMods.Control && e.Key is Key.OemOpenBrackets or Key.OemCloseBrackets or Key.OemPipe or Key.OemMinus)
            Send(e.Key switch { Key.OemOpenBrackets => "\x1b", Key.OemPipe => "\x1c", Key.OemCloseBrackets => "\x1d", _ => "\x1f" });
        else e.Handled = false; // printable text (including Cyrillic, AltGr and IME) comes through TextInput
    }

    async Task ClipboardAsync(bool copy)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try
        {
            if (copy)
            {
                if (_screen.Selection.HasSelection) await clipboard.SetTextAsync(_screen.Selection.GetSelectionText());
            }
            else if (await clipboard.TryGetTextAsync() is { Length: > 0 } text && !_disposed)
            {
                if (Encoding.UTF8.GetByteCount(text) > 65536 || (!_screen.BracketedPasteMode && text.IndexOfAny(['\n', '\r']) >= 0))
                {
                    Error?.Invoke(L.T("Лимит вставки 64 КиБ. Для нескольких строк включите bracketed paste в оболочке."));
                    return;
                }
                _screen.Selection.ClearSelection();
                _screen.ScrollToBottom();
                _screen.Paste(text);
                InvalidateVisual();
            }
        }
        catch (Exception ex) { Error?.Invoke(ex.Message); }
    }

    (int X, int Y) Cell(PointerEventArgs e)
    {
        var point = e.GetPosition(this);
        return (Math.Clamp((int)(point.X / _cellWidth), 0, _screen.Cols - 1),
            Math.Clamp((int)(point.Y / _cellHeight), 0, _screen.Rows - 1));
    }

    bool Report(PointerEventArgs e, XMouse button, XEvent type)
    {
        if (_screen.MouseTrackingMode == XTerm.Input.MouseTrackingMode.None || e.KeyModifiers.HasFlag(KeyModifiers.Shift)) return false;
        var (x, y) = Cell(e);
        var report = _screen.GenerateMouseEvent(button, x, y, type, Modifiers(e.KeyModifiers));
        if (!string.IsNullOrEmpty(report)) Input?.Invoke(report);
        return true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        Focus();
        e.Handled = true;
        var p = e.GetCurrentPoint(this).Properties;
        if (Report(e, p.IsLeftButtonPressed ? XMouse.Left : p.IsRightButtonPressed ? XMouse.Right : XMouse.Middle, XEvent.Down)) return;
        if (!p.IsLeftButtonPressed) return;
        _selecting = true;
        e.Pointer.Capture(this);
        var (x, y) = Cell(e);
        _screen.Selection.StartSelection(x, y, e.ClickCount switch { 2 => SelectionMode.Word, 3 => SelectionMode.Line, _ => SelectionMode.Normal });
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (!_selecting)
        {
            var down = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed;
            Report(e, down ? XMouse.Left : XMouse.None, down ? XEvent.Drag : XEvent.Move);
            return;
        }
        var (x, y) = Cell(e);
        _screen.Selection.UpdateSelection(x, y);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (!_selecting)
        {
            Report(e, e.InitialPressMouseButton switch
            {
                MouseButton.Right => XMouse.Right, MouseButton.Middle => XMouse.Middle, _ => XMouse.Left,
            }, XEvent.Up);
            return;
        }
        _selecting = false;
        e.Pointer.Capture(null);
        _screen.Selection.EndSelection();
        InvalidateVisual();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        e.Handled = true;
        var up = e.Delta.Y > 0;
        if (Report(e, up ? XMouse.WheelUp : XMouse.WheelDown, up ? XEvent.WheelUp : XEvent.WheelDown)) return;
        if (_screen.IsAlternateBufferActive) Send(_screen.GenerateKeyInput(up ? XKey.UpArrow : XKey.DownArrow, XMods.None));
        else _screen.ScrollLines(up ? -3 : 3);
        InvalidateVisual();
    }

    static FormattedText Text(string text, IBrush ink, AttributeData a) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(Family, a.IsItalic() ? FontStyle.Italic : FontStyle.Normal, a.IsBold() ? FontWeight.Bold : FontWeight.Normal),
            FontSize, ink);

    IBrush ColorBrush(int color)
    {
        if (_brushes.TryGetValue(color, out var brush)) return brush;
        if (_brushes.Count >= 1024) _brushes.Clear();
        return _brushes[color] = new SolidColorBrush(Color.FromUInt32(0xFF000000 | (uint)color));
    }

    int Resolve(ColorMode mode, int color, int fallback) => mode switch
    {
        ColorMode.Default => fallback,
        ColorMode.RGB => color,
        _ => _screen.Colors[color],
    };

    public override void Render(DrawingContext dc)
    {
        if (_disposed) return;
        var b = _screen.Buffer;
        var palette = _screen.Colors;
        var bg = _screen.ReverseVideo ? palette.Foreground : palette.Background;
        dc.FillRectangle(ColorBrush(bg), new Rect(Bounds.Size));
        var text = new StringBuilder(_screen.Cols);
        for (var y = 0; y < _screen.Rows; y++)
        {
            if (b.Lines[b.YDisp + y] is not { } line) continue;
            var end = Math.Min(line.Length, _screen.Cols);
            for (var x = 0; x < end;)
            {
                var start = x;
                var cell = line[x];
                var a = cell.Attributes;
                var selected = _screen.Selection.IsCellSelected(x, y);
                text.Clear();
                // Batch adjacent characters of the same style, keeping wide glyphs in their own cells.
                do
                {
                    var c = line[x];
                    if (c.Width != 0) text.Append(c.Content);
                    x++;
                } while (x < end && cell.Width == 1 && line[x].Width == 1 && line[x].Attributes.Equals(a)
                    && selected == _screen.Selection.IsCellSelected(x, y));

                var fg = Resolve(a.GetFgColorKind(), a.GetFgColor(), palette.Foreground);
                var paper = Resolve(a.GetBgColorKind(), a.GetBgColor(), palette.Background);
                if (a.IsInverse() ^ _screen.ReverseVideo) (fg, paper) = (paper, fg);
                if (selected) (paper, fg) = (_selection, 0xFFFFFF);
                var rect = new Rect(start * _cellWidth, y * _cellHeight, (x - start) * _cellWidth, _cellHeight);
                if (paper != bg) dc.FillRectangle(ColorBrush(paper), rect);
                if (a.IsInvisible() || cell.Width == 0) continue;
                var ink = ColorBrush(fg);
                var value = text.ToString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    var run = Text(value, ink, a);
                    using var opacity = dc.PushOpacity(a.IsDim() ? 0.6 : 1);
                    dc.DrawText(run, new Point(rect.X, rect.Y + (_cellHeight - run.Height) / 2));
                }
                if (a.IsUnderline()) dc.FillRectangle(ink, new Rect(rect.X, rect.Bottom - 2, rect.Width, 1));
                if (a.IsStrikethrough()) dc.FillRectangle(ink, new Rect(rect.X, rect.Center.Y, rect.Width, 1));
            }
        }
        if (_screen.CursorVisible && b.IsAtBottom && IsFocused)
        {
            var rect = new Rect(Math.Min(b.X, _screen.Cols - 1) * _cellWidth, b.Y * _cellHeight, _cellWidth, _cellHeight);
            if (_screen.Options.CursorStyle == CursorStyle.Underline)
                dc.FillRectangle(_caret, new Rect(rect.X, rect.Bottom - 2, rect.Width, 2));
            else if (_screen.Options.CursorStyle == CursorStyle.Bar)
                dc.FillRectangle(_caret, new Rect(rect.X, rect.Y, 2, rect.Height));
            else dc.DrawRectangle(_caretFill, new Pen(_caret), rect);
        }
        if (!b.IsAtBottom && b.Length > 0)
            dc.FillRectangle(_caret, new Rect(Bounds.Width - 3, Bounds.Height * b.YDisp / b.Length, 3,
                Math.Max(4, Bounds.Height * _screen.Rows / b.Length)));
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (Application.Current is App app) app.DesignChanged -= ApplyDesign;
        _disposed = true;
        _screen.Dispose();
        Input = null;
        Resized = null;
        Error = null;
    }
}
