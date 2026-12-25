using AuroraMail.Helpers;
using AuroraMail.Data;
using AuroraMail.Models;
using MailKit;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace AuroraMail.Services;

/// <summary>Borrador / correo saliente (lo usa la ventana Redactar y la respuesta rápida).</summary>
public class Draft
{
    public int AccountId { get; set; }
    public string To { get; set; } = "";
    public string Cc { get; set; } = "";
    public string Bcc { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Html { get; set; } = "";
    public string Text { get; set; } = "";
    public List<string> Attachments { get; set; } = new();
    public string? InReplyTo { get; set; }
    public string? References { get; set; }
    /// <summary>Si viene de "Responder", el mensaje original (para marcarlo y citarlo).</summary>
    public long? ReplyToMessageId { get; set; }
    /// <summary>Si es la continuación de un borrador del servidor: se elimina al enviar o al guardar el nuevo.</summary>
    public long? ReplacesDraftMessageId { get; set; }
    /// <summary>Mostrar en el editor las imágenes remotas del original (si no, quedan bloqueadas).</summary>
    public bool AllowRemoteImages { get; set; }
    /// <summary>«Avísame si no responden» en N días (0 = no).</summary>
    public int RemindDays { get; set; }
}

/// <summary>
/// Bandeja de salida: cada correo se guarda en disco antes de cerrar la ventana Redactar y solo se borra
/// cuando el servidor lo acepta. Cubre deshacer envío, envío programado y reintentos sin conexión.
/// </summary>
public static class OutboxService
{
    public const long MaxAttachmentBytes = 25L * 1024 * 1024;

    /// <summary>Correo en cola con posibilidad de deshacer (la UI muestra "Enviando… Deshacer").</summary>
    public static event Action<OutboxItem>? Queued;
    public static event Action<OutboxItem>? Sent;
    /// <summary>No salió: se reintentará solo (Waiting) o necesita al usuario (Failed / Uncertain).</summary>
    public static event Action<OutboxItem>? NotSent;
    /// <summary>Cambió el contenido de la bandeja de salida.</summary>
    public static event Action? Changed;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, OutboxItem> Items = new();
    private static readonly Dictionary<string, CancellationTokenSource> Waits = new();
    private static readonly HashSet<string> Running = new();
    private static bool _stopping;

    public static List<OutboxItem> Snapshot()
    {
        lock (Gate) return Items.Values.OrderBy(i => i.DueUtc).ToList();
    }

    /// <summary>Al arrancar: retoma lo que quedó pendiente.</summary>
    public static void Start()
    {
        foreach (var i in OutboxStore.Load())
        {
            if (i.State == OutboxState.Sending)
            {
                i.State = OutboxState.Uncertain;
                i.LastError = L.T("Aurora Mail se cerró mientras se enviaba. Mira en Enviados antes de reintentar.");
            }
            lock (Gate) Items[i.Id] = i;
            if (i.State == OutboxState.Uncertain) TrySave(i);
            if (i.State == OutboxState.Waiting) Run(i);
        }
        Changed?.Invoke();
    }

    /// <summary>Guarda el correo en disco y lo pone en cola. Si no se puede guardar, lanza la excepción (la ventana sigue abierta).</summary>
    public static OutboxItem Queue(Draft d, bool undo = true, DateTime? sendAtUtc = null)
    {
        int secs = undo ? Math.Max(0, SettingsService.Current.UndoSendSeconds) : 0;
        var item = new OutboxItem
        {
            Draft = System.Text.Json.JsonSerializer.Deserialize<Draft>(System.Text.Json.JsonSerializer.Serialize(d))!,
            DueUtc = sendAtUtc ?? DateTime.UtcNow.AddSeconds(secs), Scheduled = sendAtUtc != null,
            MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(GetAccount(d.AccountId).Email.Split('@')[^1])
        };
        try { OutboxStore.CopyAttachments(item); OutboxStore.Save(item); }
        catch { OutboxStore.Delete(item.Id); throw; }
        lock (Gate) Items[item.Id] = item;
        Run(item);
        Changed?.Invoke();
        if (undo || item.Scheduled) Queued?.Invoke(item);
        return item;
    }

    /// <summary>Saca el correo de la cola para seguir editándolo. Devuelve null si ya se está enviando o salió.</summary>
    public static Draft? TakeBack(string id)
    {
        OutboxItem? item;
        lock (Gate)
        {
            if (!Items.TryGetValue(id, out item) || item.State == OutboxState.Sending) return null;
            Items.Remove(id);
            if (Waits.Remove(id, out var w)) w.Cancel();
        }
        // Los adjuntos pasan a la carpeta de borradores: la de la bandeja de salida se borra.
        var d = item.Draft;
        for (int i = 0; i < d.Attachments.Count; i++)
        {
            var folder = Path.Combine(AppPaths.TempDir, "borrador", Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(folder);
            var to = Path.Combine(folder, Path.GetFileName(d.Attachments[i]));
            File.Copy(d.Attachments[i], to, true);
            d.Attachments[i] = to;
        }
        Erase(id);
        Changed?.Invoke();
        return d;
    }

    public static void Discard(string id)
    {
        lock (Gate)
        {
            if (!Items.TryGetValue(id, out var item) || item.State == OutboxState.Sending) return;
            Items.Remove(id);
            if (Waits.Remove(id, out var w)) w.Cancel();
        }
        Erase(id);
        Changed?.Invoke();
    }

    /// <summary>«Reintentar» o «Enviar ahora».</summary>
    public static void SendNow(string id)
    {
        OutboxItem? item;
        lock (Gate)
        {
            if (!Items.TryGetValue(id, out item) || item.State == OutboxState.Sending) return;
            item.State = OutboxState.Waiting; item.DueUtc = DateTime.UtcNow; item.Scheduled = false;
            if (Waits.TryGetValue(id, out var w)) w.Cancel();
        }
        TrySave(item);
        Run(item);
        Changed?.Invoke();
    }

    /// <summary>Volvió la red o se pulsó «Sincronizar ahora»: adelanta los reintentos (no los programados ni los que aún se pueden deshacer).</summary>
    public static void Kick()
    {
        foreach (var i in Snapshot().Where(i => i.State == OutboxState.Waiting && i.Attempts > 0)) SendNow(i.Id);
    }

    /// <summary>Al salir: envía ya lo que esperaba el «Deshacer». Lo que no dé tiempo queda en disco para la próxima vez.</summary>
    public static async Task FlushOnExitAsync(TimeSpan max)
    {
        foreach (var i in Snapshot().Where(i => i.State == OutboxState.Waiting && !i.Scheduled && i.Attempts == 0)) SendNow(i.Id);
        var end = DateTime.UtcNow + max;
        while (DateTime.UtcNow < end)
        {
            var busy = Snapshot().Any(i => i.State == OutboxState.Sending || i.State == OutboxState.Waiting && !i.Scheduled && i.Attempts == 0);
            if (!busy) break;
            await Task.Delay(150);
        }
        lock (Gate) { _stopping = true; foreach (var w in Waits.Values) w.Cancel(); }
    }

    private static readonly object Disk = new();

    /// <summary>Guarda el estado, salvo que el correo ya haya salido de la cola: si no, reaparecería y se enviaría otra vez.</summary>
    private static void TrySave(OutboxItem i)
    {
        lock (Disk)
        {
            lock (Gate) if (!Items.ContainsKey(i.Id)) return;
            try { OutboxStore.Save(i); } catch (Exception ex) { App.Log(ex); }
        }
    }

    /// <summary>Borra del disco un correo que ya no está en la cola.</summary>
    private static void Erase(string id) { lock (Disk) OutboxStore.Delete(id); }

    private static void Run(OutboxItem item)
    {
        lock (Gate) if (!Running.Add(item.Id)) return; // ya hay un ciclo esperando: SendNow lo despierta
        _ = Task.Run(async () =>
        {
            try { await LoopAsync(item); }
            catch (Exception ex) { App.Log(ex); }
            finally
            {
                bool again;
                lock (Gate) { Running.Remove(item.Id); again = !_stopping && Items.ContainsKey(item.Id) && item.State == OutboxState.Waiting; }
                if (again) Run(item); // se pulsó «Reintentar» justo al terminar el ciclo anterior
            }
        });
    }

    private static async Task LoopAsync(OutboxItem item)
    {
        while (true)
        {
            CancellationTokenSource wait;
            TimeSpan left;
            lock (Gate)
            {
                if (_stopping || !Items.ContainsKey(item.Id) || item.State != OutboxState.Waiting) return;
                left = item.DueUtc - DateTime.UtcNow;
                Waits[item.Id] = wait = new CancellationTokenSource();
            }
            if (left > TimeSpan.Zero)
            {
                // Tramos de 1 min: si el equipo se suspende o cambia la hora, se vuelve a mirar el reloj.
                try { await Task.Delay(left > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : left, wait.Token); }
                catch (OperationCanceledException) { }
                continue;
            }
            lock (Gate)
            {
                if (_stopping || !Items.ContainsKey(item.Id) || item.State != OutboxState.Waiting) return;
                item.State = OutboxState.Sending;
                Waits.Remove(item.Id);
            }
            TrySave(item);
            Changed?.Invoke();
            var (ok, state, error) = await DeliverAsync(item);
            if (ok)
            {
                lock (Gate) Items.Remove(item.Id);
                Erase(item.Id);
                Changed?.Invoke();
                Sent?.Invoke(item);
                return;
            }
            lock (Gate)
            {
                item.State = state; item.LastError = error; item.Attempts++;
                item.DueUtc = DateTime.UtcNow.AddSeconds(Math.Min(900, 30 * Math.Pow(2, Math.Min(item.Attempts - 1, 5))));
            }
            TrySave(item);
            Changed?.Invoke();
            if (state != OutboxState.Waiting || item.Attempts == 1) NotSent?.Invoke(item); // sin conexión se avisa solo la primera vez
        }
    }

    /// <summary>Entrega por SMTP. Distingue lo que se puede reintentar sin riesgo de duplicar el correo.</summary>
    private static async Task<(bool Ok, OutboxState State, string? Error)> DeliverAsync(OutboxItem item)
    {
        MimeMessage msg; Account a;
        try { a = GetAccount(item.Draft.AccountId); msg = Build(a, item.Draft); msg.MessageId = item.MessageId; }
        catch (Exception ex) { App.Log(ex); return (false, OutboxState.Failed, ex.Message); }

        MailKit.Net.Smtp.SmtpClient smtp;
        try { smtp = await MailConnection.ConnectSmtpAsync(a, CancellationToken.None); }
        catch (Exception ex)
        {
            bool needsUser = ex is MailKit.Security.AuthenticationException or MailKit.Security.SslHandshakeException or InvalidOperationException
                             && ex is not VpnDownException;
            return (false, needsUser ? OutboxState.Failed : OutboxState.Waiting, MailConnection.Friendly(ex));
        }
        using (smtp)
        {
            try { await smtp.SendAsync(msg); }
            catch (MailKit.Net.Smtp.SmtpCommandException ex) // el servidor contestó: seguro que no lo aceptó
            {
                return (false, (int)ex.StatusCode is >= 400 and < 500 ? OutboxState.Waiting : OutboxState.Failed, MailConnection.Friendly(ex));
            }
            catch (InvalidOperationException ex) { return (false, OutboxState.Failed, ex.Message); }
            catch (Exception ex)
            {
                return (false, OutboxState.Uncertain, L.T("Se cortó la conexión durante el envío (") + MailConnection.Friendly(ex) + L.T("). Mira en Enviados antes de reintentar."));
            }
            try { await smtp.DisconnectAsync(true); } catch { } // ya está entregado
        }
        try { await AfterSentAsync(a, item, msg); } catch (Exception ex) { App.Log(ex); }
        return (true, OutboxState.Sending, null);
    }

    public static Account GetAccount(int id)
    {
        using var db = new MailDbContext();
        return db.Accounts.Find(id) ?? throw new InvalidOperationException(L.T("La cuenta ya no existe."));
    }

    public static MimeMessage Build(Account a, Draft d)
    {
        var msg = new MimeMessage();
        msg.From.Add(new MailboxAddress(string.IsNullOrWhiteSpace(a.DisplayName) ? a.Email : a.DisplayName, a.Email));
        AddAll(msg.To, d.To); AddAll(msg.Cc, d.Cc); AddAll(msg.Bcc, d.Bcc);
        msg.Subject = d.Subject;
        if (!string.IsNullOrEmpty(d.InReplyTo)) msg.InReplyTo = d.InReplyTo;
        if (!string.IsNullOrEmpty(d.References))
            foreach (var r in d.References.Split(' ', StringSplitOptions.RemoveEmptyEntries)) msg.References.Add(r);

        var body = new BodyBuilder { TextBody = d.Text };
        // Las imágenes en línea (data:) se envían como partes incrustadas "cid:" para que los clientes las muestren.
        var html = System.Text.RegularExpressions.Regex.Replace(d.Html, "src=\"data:(image/[a-z+.-]+);base64,([^\"]+)\"", m =>
        {
            try
            {
                var bytes = Convert.FromBase64String(m.Groups[2].Value);
                var res = body.LinkedResources.Add("imagen" + (body.LinkedResources.Count + 1), bytes, ContentType.Parse(m.Groups[1].Value));
                res.ContentId = MimeKit.Utils.MimeUtils.GenerateMessageId();
                return $"src=\"cid:{res.ContentId}\"";
            }
            catch { return m.Value; }
        });
        body.HtmlBody = WrapHtml(html);
        foreach (var path in d.Attachments) body.Attachments.Add(path);
        msg.Body = body.ToMessageBody();
        return msg;
    }

    private static string WrapHtml(string inner) =>
        "<html><body style=\"font-family:'Segoe UI',Arial,sans-serif;font-size:14px\">" + inner + "</body></html>";

    private static void AddAll(InternetAddressList list, string raw)
    {
        foreach (var m in ParseRecipients(raw).Ok) list.Add(m);
    }

    private static readonly System.Text.RegularExpressions.Regex EmailRx =
        new(@"^[A-Za-z0-9._%+'\-]+@[A-Za-z0-9\-]+(\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static bool IsValidEmail(string s) => EmailRx.IsMatch(s.Trim());

    /// <summary>Guarda los destinatarios usados (los más recientes primero, máx. 500) para las sugerencias.</summary>
    public static void RememberRecipients(IEnumerable<string> addresses)
    {
        var s = SettingsService.Current;
        lock (s)
        {
            foreach (var a in addresses.Select(x => x.Trim().ToLowerInvariant()).Where(IsValidEmail).Reverse())
            {
                s.RecentRecipients.Remove(a);
                s.RecentRecipients.Insert(0, a);
            }
            if (s.RecentRecipients.Count > 500) s.RecentRecipients.RemoveRange(500, s.RecentRecipients.Count - 500);
        }
        SettingsService.Save();
    }

    /// <summary>
    /// Separa destinatarios escritos como «correo», «Nombre &lt;correo&gt;» o «"Apellido, Nombre" &lt;correo&gt;»,
    /// separados por coma o punto y coma. Un nombre con coma sin comillas (Pérez, Ana &lt;x@y.com&gt;) también se acepta.
    /// </summary>
    public static (List<MailboxAddress> Ok, List<string> Bad) ParseRecipients(string raw)
    {
        var ok = new List<MailboxAddress>();
        var bad = new List<string>();
        // 1) Trocear por , o ; fuera de <…> y de comillas
        var tokens = new List<string>();
        var cur = new System.Text.StringBuilder();
        bool inAngle = false, inQuote = false;
        foreach (var ch in raw ?? "")
        {
            if (ch == '"') inQuote = !inQuote;
            else if (ch == '<' && !inQuote) inAngle = true;
            else if (ch == '>' && !inQuote) inAngle = false;
            if ((ch == ',' || ch == ';') && !inAngle && !inQuote) { tokens.Add(cur.ToString()); cur.Clear(); continue; }
            cur.Append(ch);
        }
        tokens.Add(cur.ToString());
        // 2) Un trozo sin @ es parte del nombre del siguiente (nombre con coma sin comillas)
        var merged = new List<string>();
        string pending = "";
        foreach (var tk in tokens.Select(t => t.Trim()).Where(t => t.Length > 0))
        {
            if (!tk.Contains('@')) { pending = pending.Length > 0 ? pending + ", " + tk : tk; continue; }
            merged.Add(pending.Length > 0 ? pending + ", " + tk : tk);
            pending = "";
        }
        if (pending.Length > 0) bad.Add(pending);
        // 3) Cada destinatario: «Nombre <correo>» o «correo»
        foreach (var item in merged)
        {
            string name = "", email = item;
            int lt = item.LastIndexOf('<'), gt = item.LastIndexOf('>');
            if (lt >= 0 && gt > lt)
            {
                email = item[(lt + 1)..gt].Trim();
                name = item[..lt].Trim().Trim('"').Trim();
            }
            email = email.Trim().Trim('"');
            if (IsValidEmail(email)) ok.Add(new MailboxAddress(name, email));
            else bad.Add(item);
        }
        return (ok, bad);
    }

    public static string? Validate(Draft d)
    {
        var parsed = new[] { d.To, d.Cc, d.Bcc }.Select(ParseRecipients).ToList();
        var bad = parsed.SelectMany(p => p.Bad).FirstOrDefault();
        if (bad != null) return L.F($"La dirección \"{bad}\" no es válida.");
        if (parsed.Sum(p => p.Ok.Count) == 0) return L.T("Añade al menos un destinatario.");
        long size = d.Attachments.Sum(p => new FileInfo(p).Length);
        if (size > MaxAttachmentBytes) return L.F($"Los adjuntos ocupan {size / 1048576.0:0.0} MB; el límite habitual es 25 MB.");
        return null;
    }

    private static async Task AfterSentAsync(Account a, OutboxItem item, MimeMessage msg)
    {
        var d = item.Draft;
        RememberRecipients(msg.To.Mailboxes.Concat(msg.Cc.Mailboxes).Concat(msg.Bcc.Mailboxes).Select(m => m.Address));
        // Gmail y Outlook guardan solos la copia en Enviados; el resto, la subimos nosotros.
        if (a.Provider is not ("gmail" or "outlook"))
        {
            try { await MailService.AppendAsync(a, FolderKind.Sent, msg, MessageFlags.Seen); }
            catch (Exception ex) { App.Trace("No se pudo guardar la copia en Enviados: " + MailConnection.Friendly(ex)); }
        }
        if (d.RemindDays > 0)
        {
            using var db = new MailDbContext();
            db.FollowUps.Add(new FollowUp
            {
                AccountId = a.Id, MessageId = item.MessageId, ThreadKey = msg.References.FirstOrDefault() ?? item.MessageId,
                Subject = d.Subject, To = d.To, SentUtc = DateTime.UtcNow, DueUtc = DateTime.UtcNow.AddDays(d.RemindDays)
            });
            await db.SaveChangesAsync();
        }
        if (d.ReplyToMessageId is long id)
        {
            using var db = new MailDbContext();
            var orig = await db.Messages.FindAsync(id);
            if (orig != null && !orig.IsRead) await MailService.SetReadAsync(new[] { orig }, true);
        }
        await RemoveReplacedDraftAsync(d);
    }

    /// <summary>Al continuar un borrador, el antiguo se elimina del servidor (si no, quedarían duplicados).</summary>
    private static async Task RemoveReplacedDraftAsync(Draft d)
    {
        if (d.ReplacesDraftMessageId is not long id) return;
        try
        {
            using var db = new MailDbContext();
            var old = await db.Messages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id);
            if (old != null) await MailService.DeleteAsync(new[] { old });
            d.ReplacesDraftMessageId = null;
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>Guarda el borrador en la carpeta Borradores del servidor.</summary>
    public static async Task SaveDraftAsync(Draft d)
    {
        var a = GetAccount(d.AccountId);
        await MailService.AppendAsync(a, FolderKind.Drafts, Build(a, d), MessageFlags.Draft | MessageFlags.Seen);
        await RemoveReplacedDraftAsync(d);
    }
}
