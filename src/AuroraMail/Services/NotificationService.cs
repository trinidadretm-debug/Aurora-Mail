using AuroraMail.Data;
using AuroraMail.Helpers;
using AuroraMail.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace AuroraMail.Services;

/// <summary>
/// Notificaciones nativas de Windows (Windows App SDK). Una por cada correo nuevo, con acciones
/// Abrir / Archivar / Marcar como leído / Respuesta rápida, que funcionan sin abrir la ventana.
/// </summary>
public static class NotificationService
{
    /// <summary>La UI debe abrir este mensaje (clic en la notificación).</summary>
    public static event Action<long>? OpenMessageRequested;
    public static event Action? ShowWindowRequested;

    private static readonly Dictionary<int, List<DateTime>> RecentByAccount = new();
    private static readonly string[] Sounds =
    {
        "ms-winsoundevent:Notification.Mail", "ms-winsoundevent:Notification.Default",
        "ms-winsoundevent:Notification.IM", "ms-winsoundevent:Notification.SMS", "ms-winsoundevent:Notification.Reminder"
    };
    private static bool _registered;

    public static void Register()
    {
        if (AppPaths.Profile != null) return; // perfil de pruebas
        try
        {
            var m = AppNotificationManager.Default;
            m.NotificationInvoked += (_, args) => Handle(args.Argument, args.UserInput);
            m.Register();
            _registered = true;
            App.Trace($"Notificaciones registradas. Setting={m.Setting}");
        }
        catch (Exception ex) { _registered = false; App.Trace("Registro de notificaciones falló: " + ex.Message); }
    }

    public static void Unregister()
    {
        try { if (_registered) AppNotificationManager.Default.Unregister(); } catch { }
    }

    /// <summary>Activación desde una notificación cuando la app estaba cerrada.</summary>
    public static void HandleLaunchActivation(AppNotificationActivatedEventArgs args) => Handle(args.Argument, args.UserInput);

    private static async void Handle(string argument, IDictionary<string, string> input)
    {
        App.Trace($"Activación de notificación: '{argument}' ({input.Count} campos)");
        var args = ParseArgs(argument);
        args.TryGetValue("action", out var action);
        long.TryParse(args.GetValueOrDefault("msg"), out var id);
        try
        {
            MailMessage? msg = null;
            if (id != 0)
            {
                using var db = new MailDbContext();
                msg = await db.Messages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id);
            }
            switch (action)
            {
                case "archive" when msg != null:
                    if (!await MailService.MoveToKindAsync(new[] { msg }, FolderKind.Archive))
                        ShowInfo(L.T("No se pudo archivar"), L.T("La cuenta no tiene carpeta de archivo."));
                    break;
                case "read" when msg != null:
                    await MailService.SetReadAsync(new[] { msg }, true);
                    break;
                case "reply" when msg != null:
                    var text = input.TryGetValue("reply", out var t) ? t : "";
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        OutboxService.Queue(ReplyBuilder.QuickReply(msg, text), undo: false); // en disco: no se pierde si falla
                        await MailService.SetReadAsync(new[] { msg }, true);
                    }
                    break;
                case "open" when id != 0:
                    OpenMessageRequested?.Invoke(id);
                    break;
                default:
                    ShowWindowRequested?.Invoke();
                    break;
            }
        }
        catch (Exception ex)
        {
            ShowInfo("Aurora Mail", L.T("No se pudo completar la acción: ") + MailConnection.Friendly(ex));
        }
    }

    // El Windows App SDK serializa los argumentos como "action=open;msg=8".
    private static Dictionary<string, string> ParseArgs(string s) =>
        s.Split(new[] { ';', '&' }, StringSplitOptions.RemoveEmptyEntries)
         .Select(p => p.Split('=', 2))
         .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : "");

    /// <summary>Muestra las notificaciones de correos nuevos (agrupa si llegan más de 3 seguidos).</summary>
    public static void ShowNewMail(Account account, IReadOnlyList<MailMessage> messages)
    {
        App.Trace($"ShowNewMail: {messages.Count} nuevos en {account.Email} (registrado={_registered}, cuenta={account.NotificationsEnabled}, permitido={SettingsService.NotificationsAllowedNow()})");
        if (!_registered || !account.NotificationsEnabled || !SettingsService.NotificationsAllowedNow()) return;
        var s = SettingsService.Current;
        var name = string.IsNullOrWhiteSpace(account.Alias) ? account.Email : account.Alias;

        int recent;
        lock (RecentByAccount)
        {
            if (!RecentByAccount.TryGetValue(account.Id, out var list)) RecentByAccount[account.Id] = list = new();
            list.RemoveAll(t => t < DateTime.Now.AddSeconds(-15));
            list.AddRange(messages.Select(_ => DateTime.Now));
            recent = list.Count;
        }

        if (s.GroupNotifications && (messages.Count > 3 || recent > 3))
        {
            int total = Math.Max(messages.Count, recent);
            var b = new AppNotificationBuilder()
                .AddArgument("action", "show")
                .AddText(L.F($"{total} correos nuevos en {name}"))
                .AddText(string.Join(" · ", messages.Take(3).Select(m => m.FromName)))
                .SetAttributionText(account.Email);
            ApplyAudio(b, account);
            var n = b.BuildNotification();
            n.Tag = $"group-{account.Id}"; n.Group = account.Id.ToString();
            AppNotificationManager.Default.Show(n);
            return;
        }

        foreach (var m in messages)
        {
            var b = new AppNotificationBuilder()
                .AddArgument("action", "open").AddArgument("msg", m.Id.ToString())
                .AddText(m.FromName)
                .AddText(m.Subject)
                .SetAttributionText($"{name} · {account.Email}")
                .SetTimeStamp(m.Date.LocalDateTime);
            if (s.NotificationPreview && !string.IsNullOrWhiteSpace(m.Preview))
                b.AddText(m.Preview.Length > 140 ? m.Preview[..140] + "…" : m.Preview);
            try
            {
                b.SetAppLogoOverride(new Uri(AvatarHelper.RenderAvatarPng(m.FromName, m.FromAddress)), AppNotificationImageCrop.Circle);
            }
            catch { }
            b.AddTextBox("reply", L.T("Escribe una respuesta…"), "");
            b.AddButton(new AppNotificationButton(L.T("Enviar"))
                .AddArgument("action", "reply").AddArgument("msg", m.Id.ToString()).SetInputId("reply"));
            b.AddButton(new AppNotificationButton(L.T("Archivar")).AddArgument("action", "archive").AddArgument("msg", m.Id.ToString()));
            b.AddButton(new AppNotificationButton(L.T("Marcar como leído")).AddArgument("action", "read").AddArgument("msg", m.Id.ToString()));
            ApplyAudio(b, account);
            var n = b.BuildNotification();
            n.Tag = m.Id.ToString(); n.Group = account.Id.ToString();
            AppNotificationManager.Default.Show(n);
            App.Trace($"Notificación mostrada: id={n.Id}"); // sin remitente ni asunto: el registro no guarda contenido
        }
    }

    private static void ApplyAudio(AppNotificationBuilder b, Account a)
    {
        if (!SettingsService.Current.NotificationSound) b.MuteAudio();
        else b.SetAudioUri(new Uri(Sounds[Math.Abs(a.Id) % Sounds.Length])); // sonido distinto por cuenta
    }

    /// <summary>Retira del Centro de notificaciones los correos ya leídos (aquí o en otro dispositivo).</summary>
    public static async void Remove(IEnumerable<long> ids)
    {
        if (!_registered) return;
        foreach (var id in ids)
        {
            try { await AppNotificationManager.Default.RemoveByTagAsync(id.ToString()); } catch { }
        }
    }

    /// <summary>Recordatorio; con mensaje asociado, el clic lo abre.</summary>
    public static void ShowReminder(string title, string text, long messageId)
    {
        if (!_registered) { App.Trace("Recordatorio: " + title); return; }
        try
        {
            var b = new AppNotificationBuilder().AddArgument("action", messageId != 0 ? "open" : "show").AddText(title).AddText(text);
            if (messageId != 0) b.AddArgument("msg", messageId.ToString());
            AppNotificationManager.Default.Show(b.BuildNotification());
        }
        catch (Exception ex) { App.Log(ex); }
    }

    public static void ShowInfo(string title, string text)
    {
        if (!_registered) return;
        try
        {
            AppNotificationManager.Default.Show(new AppNotificationBuilder()
                .AddArgument("action", "show").AddText(title).AddText(text).MuteAudio().BuildNotification());
        }
        catch { }
    }
}
