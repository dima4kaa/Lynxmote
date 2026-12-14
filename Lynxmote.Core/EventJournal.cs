using System.Text.Json;

namespace Lynxmote.Core;

/// <summary>Newest events first. Each line stands alone, so a damaged entry does not hide the rest.</summary>
public sealed class EventJournal(string path)
{
    public const int Limit = 300;
    public string FilePath { get; } = Path.GetFullPath(path);
    public string? Problem { get; private set; }
    bool _unreadable;

    public static EventJournal ForProfile(AppSettings settings)
    {
        var folder = settings.DemoOnly
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lynxmote", "Demo")
            : Path.GetDirectoryName(Path.GetFullPath(settings.FilePath))!;
        return new(Path.Combine(folder, "events.jsonl"));
    }

    public IReadOnlyList<AlertEvent> Read()
    {
        var events = new List<AlertEvent>();
        Problem = null;
        _unreadable = false;
        try
        {
            foreach (var line in File.ReadLines(FilePath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    if (JsonSerializer.Deserialize<AlertEvent>(line) is { ResourceName: not null, Message: not null } e
                        && e.Time != default && Enum.IsDefined(e.Severity))
                    {
                        events.Add(e);
                        if (events.Count == Limit) break;
                        continue;
                    }
                }
                catch (JsonException) { }
                Problem = L.T("Часть записей повреждена и пропущена.");
            }
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Do not overwrite an existing history we were unable to read.
            _unreadable = true;
            Problem = L.T("Не удалось прочитать журнал. Новые события доступны до закрытия приложения.");
            Log.Write("events", e.Message);
        }
        return events;
    }

    /// <summary>Replace only after the new, bounded snapshot is fully written. No application settings are serialized.</summary>
    public bool Save(IEnumerable<AlertEvent> events)
    {
        if (_unreadable) return false;
        var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            using (var file = new StreamWriter(temp))
                foreach (var e in events.Take(Limit)) file.WriteLine(JsonSerializer.Serialize(e));
            File.Move(temp, FilePath, overwrite: true);
            Problem = null;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Problem = L.T("Не удалось сохранить журнал. Проверьте доступ к папке и свободное место.");
            Log.Write("events", e.Message);
            try { File.Delete(temp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }
}
