using System.Text;
using Avalonia.Threading;
using Lynxmote.Core;

namespace Lynxmote.App;

/// <summary>Local demo only. All answers come from the simulated row or DemoTerminal, never an OS shell.</summary>
sealed class DemoShell : IDisposable
{
    readonly TerminalView _view;
    readonly DemoTerminal _commands;
    readonly ResourceRow _row;
    readonly Action _exit;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    readonly List<string> _history = [];
    readonly CancellationTokenSource _stop = new();
    int _index;
    string _line = "";
    bool _busy;

    public DemoShell(TerminalView view, DemoTerminal commands, ResourceRow row, Action exit)
    {
        (_view, _commands, _row, _exit) = (view, commands, row, exit);
        _timer.Tick += (_, _) => DrawTop();
        _view.Input += Read;
        Write("\e[1;34mLynxmote\e[0m · " + L.T("Демо без подключения к серверу. Наберите top и нажмите Enter. Для выхода нажмите q.") + "\r\n\r\n");
        Prompt();
    }

    void Write(string text) => _view.Feed(Encoding.UTF8.GetBytes(text));
    void Prompt() => Write($"\r\e[2K\e[32m{_commands.Prompt}\e[0m {_line}");

    void DrawTop()
    {
        Write($"\e[H\e[2J\e[1;36m{_row.Name}\e[0m    {DateTime.Now:HH:mm:ss}    {_row.StatusText}\r\n\r\n" +
              $"\e[7m CPU      RAM      {L.T("Память"),-12} \e[0m\r\n" +
              $" {_row.CpuText,-8} {_row.MemPctText,-8} {_row.MemText}\r\n\r\n" +
              $"{L.T("Диск")}   {_row.DiskText}\r\n{L.T("Сеть")}   {_row.NetText}\r\n\r\n\e[90m" +
              L.T("q или Ctrl+C для выхода") + "\e[0m");
    }

    async void Read(string input)
    {
        if (_timer.IsEnabled)
        {
            if (input is "q" or "Q" or "\x03" or "\e")
            {
                _timer.Stop();
                Write("\e[?25h\e[?1049l");
                Prompt();
            }
            return;
        }
        if (_busy) return;
        switch (input)
        {
            case "\e[A": _index = Math.Max(0, _index - 1); _line = _history.ElementAtOrDefault(_index) ?? ""; break;
            case "\e[B": _index = Math.Min(_history.Count, _index + 1); _line = _history.ElementAtOrDefault(_index) ?? ""; break;
            case "\x7f" or "\b": if (_line.Length > 0) _line = _line[..^1]; break;
            case "\x03": _line = ""; Write("^C\r\n"); break;
            case "\x0c": Write("\e[2J\e[H"); break;
            case "\x04" when _line.Length == 0: _exit(); return;
            case "\r":
                var command = _line.Trim();
                _line = "";
                Write("\r\n");
                if (command.Length == 0) break;
                _history.Add(command);
                _index = _history.Count;
                if (command == "exit") { _exit(); return; }
                if (command == "clear") { Write("\e[2J\e[H"); break; }
                if (command is "top" or "htop")
                {
                    Write("\e[?1049h\e[?25l");
                    DrawTop();
                    _timer.Start();
                    return;
                }
                _busy = true;
                try
                {
                    var result = await _commands.RunAsync(command, _stop.Token);
                    if (result.Output.Length > 0) Write(result.Output.ReplaceLineEndings("\r\n") + "\r\n");
                }
                catch (OperationCanceledException) { return; }
                finally { _busy = false; }
                break;
            default:
                if (input.Any(char.IsControl) || _line.Length + input.Length > _view.GridSize.Columns - _commands.Prompt.Length - 2) return;
                _line += input;
                break;
        }
        Prompt();
    }

    public void Dispose()
    {
        _timer.Stop();
        _view.Input -= Read;
        _stop.Cancel();
        _stop.Dispose();
    }
}
