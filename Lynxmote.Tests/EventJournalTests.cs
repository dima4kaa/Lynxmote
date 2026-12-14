using Avalonia.Controls;
using Avalonia.Headless;
using Lynxmote.App;
using Lynxmote.Core;

namespace Lynxmote.Tests;

public sealed class EventJournalTests : IDisposable
{
    readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("Lynxmote-journal-");
    string PathToLog => Path.Combine(_folder.FullName, "events.jsonl");
    public void Dispose() => _folder.Delete(recursive: true);

    static AlertEvent Sample(int i) => new(new DateTime(2026, 12, 12, 23, 58, 0, DateTimeKind.Local).AddSeconds(i),
        (Severity)(i % 3), "100 · веб", $"Событие {i}\nстрока 2", "lab:qemu/100", "Стенд");

    [Fact]
    public void Keeps_the_latest_300_in_order_with_dates_unicode_and_navigation_keys()
    {
        var journal = new EventJournal(PathToLog);
        Assert.Empty(journal.Read());
        Assert.Null(journal.Problem);
        var newestFirst = Enumerable.Range(0, 330).Select(Sample).Reverse().ToArray();
        Assert.True(journal.Save(newestFirst));
        Assert.Equal(300, File.ReadLines(PathToLog).Count());
        Assert.Equal(newestFirst.Take(300), new EventJournal(PathToLog).Read());
        Assert.Single(_folder.GetFiles());
    }

    [Fact]
    public void Bad_or_truncated_records_do_not_hide_the_rest_of_the_history()
    {
        var journal = new EventJournal(PathToLog);
        var server = Sample(2) with { Id = null, SourceName = null };
        Assert.True(journal.Save([server, Sample(1)]));
        var lines = File.ReadAllLines(PathToLog);
        File.WriteAllLines(PathToLog, [lines[0], "{}", "null", "", "broken", lines[1], "{\"Time\":"]);
        Assert.Equal([server, Sample(1)], journal.Read());
        Assert.NotNull(journal.Problem);
        Assert.True(journal.Save([]));
        Assert.Null(journal.Problem);
        Assert.Empty(new EventJournal(PathToLog).Read());
    }

    [Fact]
    public void Failed_read_cannot_replace_the_existing_log_after_the_lock_is_released()
    {
        var journal = new EventJournal(PathToLog);
        Assert.True(journal.Save([Sample(1)]));
        using (File.Open(PathToLog, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Empty(journal.Read());
            Assert.NotNull(journal.Problem);
        }
        Assert.False(journal.Save([Sample(2)]));
        Assert.False(journal.Save([]));
        Assert.Equal(Sample(1), Assert.Single(journal.Read()));
        Assert.Null(journal.Problem);
        Assert.True(journal.Save([Sample(2), Sample(1)]));
    }

    [Fact]
    public void An_unavailable_output_folder_does_not_break_monitoring_or_claim_success()
    {
        File.WriteAllText(PathToLog, "unchanged");
        var journal = new EventJournal(Path.Combine(PathToLog, "blocked.jsonl"));
        Assert.False(journal.Save([Sample(1)]));
        Assert.NotNull(journal.Problem);
        Assert.Equal("unchanged", File.ReadAllText(PathToLog));
    }

    [Fact]
    public void Isolated_demo_and_real_settings_have_separate_histories()
    {
        var settings = AppSettings.Load(Path.Combine(_folder.FullName, "settings.json"));
        settings.Servers.Add(new() { ProtectedSecret = "must-not-be-saved", SshUser = "private-user" });
        var journal = EventJournal.ForProfile(settings);
        Assert.Equal(PathToLog, journal.FilePath);
        Assert.NotEqual(journal.FilePath, EventJournal.ForProfile(AppSettings.OfflineDemo()).FilePath);
        Assert.True(journal.Save([Sample(0)]));
        Assert.DoesNotContain("private-user", File.ReadAllText(journal.FilePath));
        Assert.DoesNotContain("must-not-be-saved", File.ReadAllText(journal.FilePath));
    }

    [Fact]
    public async Task Narrow_windows_return_the_inspector_when_the_log_closes()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(() =>
        {
            var settings = AppSettings.OfflineDemo();
            var vm = new MainViewModel(settings, new EventJournal(PathToLog));
            var app = new MainWindow { DataContext = vm, Width = 1366 };
            app.Show();
            try
            {
                Assert.True(vm.InspectorOpen);
                vm.IsLogOpen = true;
                app.UpdateLayout();
                Assert.False(vm.InspectorOpen);
                Assert.True(settings.InspectorOpen);
                vm.IsLogOpen = false;
                Assert.True(vm.InspectorOpen);
                vm.RoomForBothPanels = true;
                vm.IsLogOpen = true;
                Assert.True(vm.InspectorOpen);
                vm.RoomForBothPanels = false;
                vm.InspectorOpen = true;
                Assert.False(vm.IsLogOpen);
            }
            finally { app.Close(); }
        }, default);
    }

    [Fact]
    public async Task Action_survives_restart_without_a_toast_and_clear_reaches_open_properties()
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(TerminalViewTests));
        await session.Dispatch(async () =>
        {
            var before = new MainViewModel(AppSettings.OfflineDemo(), new EventJournal(PathToLog));
            var machine = new ResourceRow("demo:qemu/100", "demo", "qemu/100");
            machine.Update(new DemoSource().Next(TimeSpan.FromSeconds(1)).First(r => r.Id == machine.LocalId), new());
            var notifications = 0;
            before.Alert += _ => notifications++;
            await before.RunAsync(PowerAction.Snapshot, [machine]);
            var action = Assert.Single(before.Events);
            Assert.Equal(1, notifications);
            Assert.Equal(machine.Key, action.Id);
            Assert.Equal("Демо-кластер", action.SourceName);
            var after = new MainViewModel(AppSettings.OfflineDemo(), new EventJournal(PathToLog));
            after.Alert += _ => notifications++;
            Assert.Equal(action, Assert.Single(after.Events));
            var properties = new PropertiesWindow(machine, after);
            var list = properties.FindControl<ItemsControl>("EventsList")!;
            var placeholder = properties.FindControl<TextBlock>("NoEvents")!;
            Assert.Single(list.Items);
            Assert.False(placeholder.IsVisible);
            after.ClearEvents();
            Assert.Empty(list.Items);
            Assert.True(placeholder.IsVisible);
            Assert.Empty(new EventJournal(PathToLog).Read());
            Assert.Equal(1, notifications);
            properties.Close();
            return true;
        }, default);
    }
}
