using Avalonia.Threading;
using Lynxmote.Core;

namespace Lynxmote.App;

public partial class MainViewModel
{
    internal Task<AlertEvent> CreateVmAsync(IVmCreator source, VmCreateRequest request, CancellationToken ct) =>
        AddGuestAsync(source, new(request.Node, ResourceKind.Vm, request.Id), request.Name,
            L.F("VM создана на ноде {0}.", request.Node), () => source.CreateVmAsync(request, ct));

    internal Task<AlertEvent> CreateContainerAsync(IGuestManager source, ContainerCreateRequest request, CancellationToken ct) =>
        AddGuestAsync(source, request.Target, request.Name, L.F("Контейнер создан на ноде {0}.", request.Node),
            () => source.CreateContainerAsync(request, ct));

    internal Task<AlertEvent> CloneGuestAsync(IGuestManager source, GuestClone request, CancellationToken ct) =>
        AddGuestAsync(source, request.Target, request.Name, L.F("Создана копия {0} на ноде {1}.", request.Original.DisplayName, request.Target.Node),
            () => source.CloneGuestAsync(request, ct));

    SourceState OnlineSource(IResourceSource source, GuestTarget target)
    {
        target.Validate();
        var state = Sources.FirstOrDefault(s => s.Source == source);
        if (state is not { Online: true } || !Nodes.Any(n => n.SourceKey == source.Key && n.Node == target.Node && n.Running && !n.Stale))
            throw new ProxmoxException(L.T("Нода недоступна."));
        return state;
    }

    async Task<AlertEvent> AddGuestAsync(IVmCreator source, GuestTarget target, string name, string message, Func<Task> submit)
    {
        var state = OnlineSource(source, target);
        var key = source.Key + ":" + target.LocalId;
        if (_rows.ContainsKey($"{source.Key}:qemu/{target.Id}") || _rows.ContainsKey($"{source.Key}:lxc/{target.Id}") ||
            state.Creating.Any(id => id.EndsWith("/" + target.Id, StringComparison.Ordinal)) || !state.Creating.Add(target.LocalId))
            throw new ProxmoxException(L.F("VM ID {0} уже занят.", target.Id));
        var display = $"{target.Id} · {name}";
        try
        {
            await submit();
        }
        catch (Exception e)
        {
            state.Creating.Remove(target.LocalId);
            ReportFailure(state, display, e);
            throw;
        }

        var created = new AlertEvent(DateTime.Now, Severity.Info, display, message, key, source.Title);
        if (!Sources.Contains(state)) return created;
        state.Deleted.Remove(target.LocalId);
        Push(created);
        await RefreshGuestListAsync(state);
        if (state.Creating.Contains(target.LocalId))
            DispatcherTimer.RunOnce(() => state.Creating.Remove(target.LocalId), TimeSpan.FromSeconds(30));
        return created;
    }

    internal Task<AlertEvent> UpdateGuestAsync(IGuestManager source, GuestUpdate request, CancellationToken ct) =>
        ChangeGuestAsync(source, request.Original, L.T("Конфигурация сохранена."), () => source.UpdateGuestAsync(request, ct));

    internal Task<AlertEvent> ResizeDiskAsync(IGuestManager source, DiskResize request, CancellationToken ct) =>
        ChangeGuestAsync(source, request.Original, L.F("Диск {0} увеличен до {1} ГиБ.", request.Disk, request.SizeGiB),
            () => source.ResizeDiskAsync(request, ct));

    internal Task<AlertEvent> DeleteGuestAsync(IGuestManager source, GuestConfig guest, string confirmation, CancellationToken ct) =>
        ChangeGuestAsync(source, guest, L.F("С ноды {0} удалено «{1}».", guest.Target.Node, guest.DisplayName),
            () => source.DeleteGuestAsync(guest, confirmation, ct), deleting: true);

    async Task<AlertEvent> ChangeGuestAsync(IGuestManager source, GuestConfig guest, string message, Func<Task> submit, bool deleting = false)
    {
        var state = OnlineSource(source, guest.Target);
        var id = guest.Target.LocalId;
        var key = source.Key + ":" + id;
        if (!_rows.TryGetValue(key, out var row) || row.GuestTarget != guest.Target || row.Stale || state.Deleting.Contains(id))
            throw new ProxmoxException(L.T("Гостевая система не найдена."));
        if (deleting) state.Deleting.Add(id);
        try
        {
            await submit();
        }
        catch (Exception e)
        {
            state.Deleting.Remove(id);
            ReportFailure(state, guest.DisplayName, e);
            throw;
        }
        var result = new AlertEvent(DateTime.Now, Severity.Info, guest.DisplayName, message, deleting ? null : key, source.Title);
        if (!Sources.Contains(state)) return result;
        Push(result);
        if (deleting)
        {
            state.Deleted.Add(id);
            state.Creating.Remove(id);
            state.Engine.Forget(id);
            RemoveRow(row);
            ForgetGuest(row);
            DispatcherTimer.RunOnce(() => state.Deleted.Remove(id), TimeSpan.FromSeconds(30));
        }
        else row.ResetAddress();
        await RefreshGuestListAsync(state);
        state.Deleting.Remove(id);
        return result;
    }

    void ForgetGuest(ResourceRow row)
    {
        var key = row.Key;
        ConfigOf(row)?.GuestLogins.Remove(row.LocalId);
        _settings.ThresholdsOf.Remove(key);
        _settings.TabOf.Remove(key);
        _settings.SectionOf.Remove(key);
        _settings.Sections.RemoveAll(section => !_settings.SectionOf.ContainsValue(section));
        foreach (var widget in Widgets.ToArray())
        {
            var cfg = widget.Config;
            // An empty selection would turn a command for one guest into a command for every guest.
            if (cfg.Key == key || cfg.Keys.RemoveAll(k => k == key) > 0 && cfg.Keys.Count == 0)
            {
                Widgets.Remove(widget);
                _settings.Widgets.Remove(cfg);
            }
        }
        UpdateGrouping();
        try { _settings.Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Push(new AlertEvent(DateTime.Now, Severity.Warning, row.Name,
                L.F("Ресурс удалён, но не удалось обновить настройки Lynxmote. {0}", e.Message)));
        }
    }

    void ReportFailure(SourceState state, string name, Exception e)
    {
        if (Sources.Contains(state))
            Push(new AlertEvent(DateTime.Now, Severity.Warning, name, L.F("Ошибка: {0}", ProxmoxSource.Describe(e)), null, state.Title));
    }

    async Task RefreshGuestListAsync(SourceState state)
    {
        // Never merge a pre-operation poll after a newer list.
        await state.CurrentPoll;
        if (!Sources.Contains(state)) return;
        if (state.CurrentPoll.IsCompleted) state.CurrentPoll = PollAsync(state);
        await state.CurrentPoll;
    }
}
