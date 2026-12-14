using System.Threading.Channels;
using Renci.SshNet;

namespace Lynxmote.Core;

public readonly record struct TerminalSize(uint Columns, uint Rows, uint Width, uint Height);

/// <summary>One SSH pseudo-terminal. Only the server echoes input, including when a password prompt turns echo off.</summary>
public sealed class InteractiveShell : IDisposable
{
    readonly ShellStream _stream;
    readonly Channel<(string? Text, TerminalSize Size)> _input =
        Channel.CreateBounded<(string?, TerminalSize)>(new BoundedChannelOptions(1024) { SingleReader = true });

    internal InteractiveShell(SshClient client, TerminalSize size)
    {
        _stream = client.CreateShellStream("xterm-256color", size.Columns, size.Rows, size.Width, size.Height, 32768);
    }

    public void Send(string text) => Queue(text, default);
    public void Resize(TerminalSize size) => Queue(null, size);

    void Queue(string? text, TerminalSize size)
    {
        // Never silently drop a keystroke (especially in the middle of a command).
        if (!_input.Writer.TryWrite((text, size)))
            _input.Writer.TryComplete(new IOException(L.T("Сервер не успевает принимать ввод. Откройте сеанс заново.")));
    }

    // ShellStream may already contain the prompt before an event handler could be registered.
    // Drain it directly, keeping at most one screen update queued on the UI thread.
    public Task RunAsync(Func<ReadOnlyMemory<byte>, Task> receive) => Task.Run(async () =>
    {
        var writer = WriteAsync();
        try
        {
            var buffer = new byte[32768];
            while (_stream.Read(buffer, 0, buffer.Length) is var count && count != 0)
                await receive(buffer.AsMemory(0, count));
        }
        finally
        {
            Dispose();
            await writer;
        }
    });

    async Task WriteAsync()
    {
        try
        {
            await foreach (var (text, size) in _input.Reader.ReadAllAsync())
            {
                if (text is null)
                    _stream.ChangeWindowSize(size.Columns, size.Rows, size.Width, size.Height);
                else
                    _stream.Write(text); // string overload flushes immediately
            }
        }
        catch
        {
            _stream.Dispose(); // wake the reader on a failed write
            throw;
        }
    }

    public void Dispose()
    {
        _input.Writer.TryComplete();
        _stream.Dispose();
    }
}
