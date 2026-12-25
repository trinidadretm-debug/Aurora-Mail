using AuroraMail.Data;
using AuroraMail.Helpers;
using AuroraMail.Models;
using CommunityToolkit.Mvvm.Input;
using H.NotifyIcon;
using Microsoft.EntityFrameworkCore;
using Microsoft.UI.Xaml.Controls;

namespace AuroraMail.Services;

/// <summary>
/// Icono en el área de notificaciones: contador de no leídos, clic = mostrar, doble clic = último correo,
/// clic derecho = menú. "Salir por completo" es lo único que cierra la app de verdad.
/// </summary>
public static class TrayService
{
    private static TaskbarIcon? _icon;
    private static MainWindow? _window;
    private static int _unread;
    private static SyncState _state = SyncState.Idle;
    private static System.Drawing.Icon? _currentIcon;
    private static MenuFlyoutItem? _statusItem;

    public static void Initialize(MainWindow window)
    {
        _window = window;
        _icon = new TaskbarIcon
        {
            ToolTipText = "Aurora Mail",
            NoLeftClickDelay = true,
            ContextMenuMode = ContextMenuMode.SecondWindow,
            LeftClickCommand = new RelayCommand(() => _window?.ShowAndFocus()),
            DoubleClickCommand = new AsyncRelayCommand(OpenLatestAsync),
        };
        _icon.ContextFlyout = BuildMenu();
        _icon.ForceCreate(false);
        Refresh();
    }

    private static MenuFlyout BuildMenu()
    {
        var menu = new MenuFlyout();
        _statusItem = new MenuFlyoutItem { Text = "Aurora Mail", IsEnabled = false };
        menu.Items.Add(_statusItem);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item(L.T("Abrir Aurora Mail"), "", () => _window?.ShowAndFocus()));
        menu.Items.Add(Item(L.T("Redactar nuevo correo"), "", () => _window?.OpenCompose(null)));
        menu.Items.Add(Item(L.T("Sincronizar ahora"), "", MailService.WakeAll));
        menu.Items.Add(Item(L.T("Marcar todo como leído"), "", () => _ = MarkAllInboxReadAsync()));
        menu.Items.Add(new MenuFlyoutSeparator());

        var dnd = new MenuFlyoutSubItem { Text = L.T("No molestar"), Icon = new FontIcon { Glyph = "" } };
        dnd.Items.Add(Item(L.T("30 minutos"), null, () => SetDnd(DateTime.Now.AddMinutes(30))));
        dnd.Items.Add(Item(L.T("1 hora"), null, () => SetDnd(DateTime.Now.AddHours(1))));
        dnd.Items.Add(Item(L.T("Hasta mañana"), null, () => SetDnd(DateTime.Today.AddDays(1).AddHours(8))));
        dnd.Items.Add(Item(L.T("Desactivar"), null, () => SetDnd(null)));
        menu.Items.Add(dnd);
        menu.Items.Add(Item(SettingsService.Current.NotificationsPaused ? L.T("Reanudar notificaciones") : L.T("Pausar notificaciones"), "", () =>
        {
            SettingsService.Current.NotificationsPaused = !SettingsService.Current.NotificationsPaused;
            SettingsService.Save();
            RebuildMenu();
        }));
        menu.Items.Add(Item(L.T("Configuración"), "", () => _window?.OpenSettings()));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item(L.T("Salir por completo"), "", App.ExitApp));
        return menu;
    }

    private static MenuFlyoutItem Item(string text, string? glyph, Action action)
    {
        var item = new MenuFlyoutItem { Text = text, Command = new RelayCommand(action) };
        if (glyph != null) item.Icon = new FontIcon { Glyph = glyph };
        return item;
    }

    private static void RebuildMenu()
    {
        if (_icon == null) return;
        _icon.ContextFlyout = BuildMenu();
        Refresh();
    }

    private static void SetDnd(DateTime? until)
    {
        SettingsService.Current.DoNotDisturbUntil = until;
        SettingsService.Save();
        Refresh();
    }

    private static async Task MarkAllInboxReadAsync()
    {
        using var db = new MailDbContext();
        var inboxIds = await db.Folders.Where(f => f.Kind == FolderKind.Inbox).Select(f => f.Id).ToListAsync();
        var unread = await db.Messages.AsNoTracking().Where(m => inboxIds.Contains(m.FolderId) && !m.IsRead).ToListAsync();
        await MailService.SetReadAsync(unread, true);
    }

    private static async Task OpenLatestAsync()
    {
        using var db = new MailDbContext();
        var inboxIds = await db.Folders.Where(f => f.Kind == FolderKind.Inbox).Select(f => f.Id).ToListAsync();
        var latest = (await db.Messages.AsNoTracking().Where(m => inboxIds.Contains(m.FolderId))
            .Select(m => new { m.Id, m.Date }).ToListAsync()).OrderByDescending(m => m.Date).FirstOrDefault();
        _window?.ShowAndFocus();
        if (latest != null) _window?.OpenMessage(latest.Id);
    }

    public static void SetUnread(int unread)
    {
        _unread = unread;
        Refresh();
    }

    public static void UpdateStatus()
    {
        _state = MailService.OverallState;
        Refresh();
    }

    private static void Refresh()
    {
        if (_icon == null) return;
        string state = _state switch
        {
            SyncState.Synced => L.T("Sincronizado en tiempo real"),
            SyncState.Syncing => L.T("Sincronizando…"),
            SyncState.Offline => L.T("Sin conexión"),
            _ => L.T("Conectando…")
        };
        var dnd = SettingsService.Current.DoNotDisturbUntil is { } u && u > DateTime.Now ? L.F($" · No molestar hasta {u:HH:mm}") : "";
        _icon.ToolTipText = _unread > 0 ? L.F($"Aurora Mail · {_unread} sin leer") : L.T("Aurora Mail · Sin correos nuevos");
        if (_statusItem != null) _statusItem.Text = L.F($"{state} · {_unread} sin leer{dnd}");
        try
        {
            var icon = AvatarHelper.RenderTrayIcon(_unread, _state == SyncState.Offline);
            _icon.UpdateIcon(icon);
            _currentIcon?.Dispose();
            _currentIcon = icon;
        }
        catch { }
    }

    public static void Dispose()
    {
        _icon?.Dispose();
        _icon = null;
    }
}
