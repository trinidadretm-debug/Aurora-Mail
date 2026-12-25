using AuroraMail.Helpers;
using System.Text.Json;
using AuroraMail.Data;
using AuroraMail.Models;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using MailFolder = AuroraMail.Models.MailFolder;

namespace AuroraMail.Services;

public enum SyncState { Idle, Syncing, Synced, Offline }

/// <summary>
/// Punto central de correo: arranca un "worker" por cuenta (conexión IMAP IDLE persistente),
/// expone las acciones (leer, mover, borrar…) y eventos para la interfaz.
/// Las acciones se aplican primero en la caché local y se envían al servidor en cola,
/// así funcionan también sin conexión.
/// </summary>
public static class MailService
{
    private static readonly Dictionary<int, AccountWorker> Workers = new();

    /// <summary>Correos nuevos que han llegado (para la lista y las notificaciones).</summary>
    public static event Action<Account, IReadOnlyList<MailMessage>>? NewMessages;
    /// <summary>Cambió el contenido de una carpeta (flags, borrados, movidos…).</summary>
    public static event Action<int /*accountId*/, int /*folderId*/>? FolderChanged;
    /// <summary>Mensajes leídos/borrados desde otro dispositivo (para retirar sus notificaciones).</summary>
    public static event Action<IReadOnlyList<long>>? MessagesNoLongerUnread;
    public static event Action? FoldersChanged;
    public static event Action? StateChanged;

    public static SyncState OverallState
    {
        get
        {
            lock (Workers)
            {
                if (Workers.Count == 0) return SyncState.Idle;
                var states = Workers.Values.Select(w => w.State).ToList();
                if (states.Any(s => s == SyncState.Syncing)) return SyncState.Syncing;
                if (states.All(s => s == SyncState.Offline)) return SyncState.Offline;
                return SyncState.Synced;
            }
        }
    }

    public static string? LastError(int accountId)
    {
        lock (Workers) return Workers.TryGetValue(accountId, out var w) ? w.LastError : null;
    }

    public static SyncState StateOf(int accountId)
    {
        lock (Workers) return Workers.TryGetValue(accountId, out var w) ? w.State : SyncState.Idle;
    }

    internal static void RaiseNew(Account a, IReadOnlyList<MailMessage> m) => NewMessages?.Invoke(a, m);
    internal static void RaiseFolderChanged(int a, int f) => FolderChanged?.Invoke(a, f);
    internal static void RaiseNoLongerUnread(IReadOnlyList<long> ids) { if (ids.Count > 0) MessagesNoLongerUnread?.Invoke(ids); }
    internal static void RaiseFoldersChanged() => FoldersChanged?.Invoke();
    internal static void RaiseState() => StateChanged?.Invoke();

    // ---------- Ciclo de vida ----------

    public static void StartAll()
    {
        StartWorkers();
        Windows.Networking.Connectivity.NetworkInformation.NetworkStatusChanged += _ => WakeAll();
    }

    private static void StartWorkers()
    {
        using var db = new MailDbContext();
        foreach (var a in db.Accounts.AsNoTracking().ToList()) Start(a);
    }

    /// <summary>En pausa: ventana oculta con «Seguir sincronizando en segundo plano» desactivado.</summary>
    public static bool Paused { get; private set; }

    public static async Task SetPausedAsync(bool paused)
    {
        if (Paused == paused) return;
        Paused = paused;
        if (paused) await StopAllAsync(); else StartWorkers();
        RaiseState();
    }

    /// <summary>Cierra todas las conexiones y vuelve a abrirlas (al encender, cambiar o apagar la VPN).</summary>
    public static async Task RestartAllAsync()
    {
        if (Paused) return;
        await Task.Run(StopAllAsync);
        StartWorkers();
    }

    public static void Start(Account a)
    {
        if (Paused) return;
        lock (Workers)
        {
            if (Workers.ContainsKey(a.Id)) return;
            var w = new AccountWorker(a);
            Workers[a.Id] = w;
            w.Start();
        }
        RaiseState();
    }

    public static async Task StopAsync(int accountId)
    {
        AccountWorker? w;
        lock (Workers) { Workers.Remove(accountId, out w); }
        if (w != null) await w.StopAsync();
        RaiseState();
    }

    public static async Task StopAllAsync()
    {
        List<AccountWorker> all;
        lock (Workers) { all = Workers.Values.ToList(); Workers.Clear(); }
        await Task.WhenAll(all.Select(w => w.StopAsync()));
    }

    /// <summary>"Sincronizar ahora" o vuelta de la red: despierta todas las conexiones.</summary>
    public static void WakeAll()
    {
        lock (Workers) foreach (var w in Workers.Values) w.Wake();
        OutboxService.Kick();
    }

    public static void ReloadAccount(Account a)
    {
        lock (Workers) if (Workers.TryGetValue(a.Id, out var w)) w.Account = a;
    }

    private static AccountWorker? Worker(int accountId)
    {
        lock (Workers) return Workers.TryGetValue(accountId, out var w) ? w : null;
    }

    // ---------- Acciones sobre mensajes ----------

    public static Task SetReadAsync(IEnumerable<MailMessage> msgs, bool read) =>
        ApplyAsync(msgs, read ? MailActionKind.MarkRead : MailActionKind.MarkUnread, null, m => m.IsRead = read);

    public static Task SetFlaggedAsync(IEnumerable<MailMessage> msgs, bool flagged) =>
        ApplyAsync(msgs, flagged ? MailActionKind.Flag : MailActionKind.Unflag, null, m => m.IsFlagged = flagged);

    public static async Task<bool> MoveToKindAsync(IEnumerable<MailMessage> msgs, FolderKind kind)
    {
        var list = msgs.ToList();
        bool all = true;
        foreach (var group in list.GroupBy(m => m.AccountId))
        {
            using var db = new MailDbContext();
            var target = await db.Folders.AsNoTracking().Where(f => f.AccountId == group.Key)
                .OrderBy(f => f.Kind == kind ? 0 : 1)
                .FirstOrDefaultAsync(f => f.Kind == kind || (kind == FolderKind.Archive && f.Kind == FolderKind.All));
            if (target == null) { all = false; continue; }
            await MoveAsync(group, target);
        }
        return all;
    }

    public static Task MoveAsync(IEnumerable<MailMessage> msgs, MailFolder target) =>
        ApplyAsync(msgs.Where(m => m.FolderId != target.Id), MailActionKind.Move, target.FullName, null, remove: true);

    public static Task DeleteAsync(IEnumerable<MailMessage> msgs) =>
        ApplyAsync(msgs, MailActionKind.Delete, null, null, remove: true);

    private static Task ApplyAsync(IEnumerable<MailMessage> msgs, MailActionKind kind, string? arg,
        Action<MailMessage>? local, bool remove = false)
    {
        var list = msgs.ToList(); // se materializa en el hilo que llama (puede venir de colecciones de la UI)
        if (list.Count == 0) return Task.CompletedTask;
        return Task.Run(() => ApplyCoreAsync(list, kind, arg, local, remove)); // escrituras en SQLite fuera de la interfaz
    }

    private static async Task ApplyCoreAsync(List<MailMessage> list, MailActionKind kind, string? arg,
        Action<MailMessage>? local, bool remove)
    {
        using (var db = new MailDbContext())
        {
            var ids = list.Select(m => m.Id).ToList();
            var rows = await db.Messages.Where(m => ids.Contains(m.Id)).ToListAsync();
            var folderIds = rows.Select(r => r.FolderId).Distinct().ToList();
            var folders = await db.Folders.Where(f => folderIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id);
            foreach (var r in rows)
            {
                if (!folders.TryGetValue(r.FolderId, out var f)) continue;
                db.PendingActions.Add(new PendingAction
                {
                    AccountId = r.AccountId, FolderFullName = f.FullName, Uid = r.Uid, Kind = kind, Argument = arg
                });
                // Contadores de no leídos locales
                bool wasUnread = !r.IsRead;
                local?.Invoke(r);
                if (remove)
                {
                    if (wasUnread) f.UnreadCount = Math.Max(0, f.UnreadCount - 1);
                    db.Messages.Remove(r);
                }
                else if (wasUnread && r.IsRead) f.UnreadCount = Math.Max(0, f.UnreadCount - 1);
                else if (!wasUnread && !r.IsRead) f.UnreadCount++;
            }
            await db.SaveChangesAsync();
            foreach (var m in list) local?.Invoke(m);
            foreach (var f in folders.Values) RaiseFolderChanged(f.AccountId, f.Id);
            RaiseFoldersChanged(); // contadores de la navegación, bandeja del sistema y barra de tareas
        }
        if (kind is MailActionKind.MarkRead or MailActionKind.Delete or MailActionKind.Move)
            RaiseNoLongerUnread(list.Select(m => m.Id).ToList());
        foreach (var acc in list.Select(m => m.AccountId).Distinct())
            Worker(acc)?.RequestFlush();
    }

    // ---------- Contenido ----------

    /// <summary>Descarga el cuerpo completo (HTML/texto + lista de adjuntos) y lo guarda en caché.</summary>
    public static async Task<MailMessage?> LoadBodyAsync(MailMessage msg, CancellationToken ct = default)
    {
        using (var db = new MailDbContext())
        {
            var cached = await db.Messages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == msg.Id, ct);
            // Los cuerpos guardados antes de la detección de adjuntos v2 se vuelven a descargar una vez
            // (podían faltar PDF/documentos enviados "en línea").
            if (cached?.BodyLoaded == true && (cached.AttachmentsJson?.Contains("\"V\":2") == true || cached.AttachmentsJson == "[]" && !cached.HasAttachments))
            {
                await RepairPreviewAsync(cached, ct);
                return cached;
            }
        }
        var w = Worker(msg.AccountId) ?? throw new InvalidOperationException(L.T("La cuenta no está conectada."));
        var mime = await w.GetMimeAsync(msg, ct);
        if (mime == null) return null;

        var attachments = AttachmentEntities(mime).Select((e, i) => new AttachmentInfo(i, AttachmentName(e, i),
            e is MimePart mp && mp.Content != null ? EstimateSize(mp) : 0,
            e.ContentType.MimeType, 2)).ToList();

        using var db2 = new MailDbContext();
        var row = await db2.Messages.FirstOrDefaultAsync(m => m.Id == msg.Id, ct);
        if (row == null) return null;
        row.BodyHtml = BuildHtml(mime);
        row.BodyText = mime.TextBody;
        row.AttachmentsJson = JsonSerializer.Serialize(attachments);
        row.HasAttachments = attachments.Count > 0;
        row.BodyLoaded = true;
        if (PreviewNeedsRepair(row.Preview)) row.Preview = PreviewFromBody(row);
        await db2.SaveChangesAsync(ct);
        return row;
    }

    // ---------- Vista previa con HTML (algunos remitentes envían el HTML como texto) ----------

    private static bool PreviewNeedsRepair(string? preview) =>
        string.IsNullOrEmpty(preview) || preview.Contains('<') && Helpers.TextUtil.CleanPreview(preview).Length < 20;

    private static string PreviewFromBody(MailMessage m)
    {
        var text = !string.IsNullOrWhiteSpace(m.BodyText) && !m.BodyText.TrimStart().StartsWith("<")
            ? m.BodyText : AiService.HtmlToText(m.BodyHtml ?? m.BodyText ?? "");
        return Helpers.TextUtil.CleanPreview(text);
    }

    private static async Task RepairPreviewAsync(MailMessage cached, CancellationToken ct)
    {
        if (!PreviewNeedsRepair(cached.Preview)) return;
        cached.Preview = PreviewFromBody(cached);
        using var db = new MailDbContext();
        await db.Messages.Where(x => x.Id == cached.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Preview, cached.Preview), ct);
        RaiseFolderChanged(cached.AccountId, cached.FolderId); // la lista muestra la vista previa nueva
    }

    /// <summary>
    /// Tamaño aproximado del adjunto sin decodificarlo (antes se decodificaba entero en memoria al abrir cada correo).
    /// </summary>
    private static long EstimateSize(MimePart p)
    {
        try
        {
            var len = p.Content?.Stream?.Length ?? 0;
            return p.ContentTransferEncoding == ContentEncoding.Base64 ? len * 3 / 4 : len;
        }
        catch { return 0; }
    }

    /// <summary>Convierte el mensaje a HTML; las imágenes "cid:" incrustadas pasan a data: URIs.</summary>
    private static string BuildHtml(MimeMessage mime)
    {
        string html = mime.HtmlBody ?? "<pre style=\"white-space:pre-wrap;font-family:inherit\">" +
            System.Net.WebUtility.HtmlEncode(mime.TextBody ?? "") + "</pre>";
        foreach (var part in mime.BodyParts.OfType<MimePart>())
        {
            if (string.IsNullOrEmpty(part.ContentId) || part.Content == null ||
                !part.ContentType.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase)) continue;
            // Solo las imágenes que el HTML usa de verdad (evita convertir imágenes grandes que no se muestran).
            var cid = "cid:" + part.ContentId.Trim('<', '>');
            if (html.IndexOf(cid, StringComparison.OrdinalIgnoreCase) < 0) continue;
            using var ms = new MemoryStream();
            part.Content.DecodeTo(ms);
            var data = $"data:{part.ContentType.MimeType};base64,{Convert.ToBase64String(ms.ToArray())}";
            html = html.Replace(cid, data, StringComparison.OrdinalIgnoreCase);
        }
        return html;
    }

    /// <summary>
    /// Todo lo que el usuario considera "adjunto": partes marcadas como adjunto, pero también PDF/documentos
    /// enviados "en línea" o sin Content-Disposition (habitual en bancos y facturas) y correos reenviados (.eml).
    /// Se excluyen solo el texto/HTML del cuerpo y las imágenes incrustadas que el HTML ya muestra.
    /// </summary>
    internal static List<MimeEntity> AttachmentEntities(MimeMessage mime)
    {
        var html = mime.HtmlBody ?? "";
        var list = new List<MimeEntity>();
        foreach (var e in mime.BodyParts)
        {
            if (e is MessagePart) { list.Add(e); continue; }
            if (e is not MimePart p) continue;
            bool named = !string.IsNullOrWhiteSpace(p.FileName) || !string.IsNullOrWhiteSpace(p.ContentType.Name);
            // Texto/HTML del propio cuerpo (sin nombre de archivo ni marca de adjunto)
            if (p is TextPart && !p.IsAttachment && !named) continue;
            // Imagen incrustada que el HTML ya muestra (cid:)
            if (!p.IsAttachment && !string.IsNullOrEmpty(p.ContentId) &&
                html.Contains("cid:" + p.ContentId.Trim('<', '>'), StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(p);
        }
        return list;
    }

    internal static string AttachmentName(MimeEntity e, int index)
    {
        string? name = e switch
        {
            MimePart p => p.FileName ?? p.ContentType.Name,
            MessagePart mp => (mp.Message?.Subject is { Length: > 0 } s ? s : null) is { } subj ? subj + ".eml" : null,
            _ => e.ContentType.Name
        };
        if (string.IsNullOrWhiteSpace(name))
            name = $"adjunto{index + 1}" + (MimeTypes.TryGetExtension(e.ContentType.MimeType, out var ext) ? ext : ".bin");
        return SafeFileName(name);
    }

    /// <summary>Nombre válido en Windows (sin \ / : * ? " &lt; &gt; |, ni nombres reservados, longitud razonable).</summary>
    public static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().Trim('.');
        if (clean.Length == 0) clean = "adjunto";
        if (clean.Length > 150)
        {
            var ext = Path.GetExtension(clean);
            clean = clean[..(150 - ext.Length)] + ext;
        }
        var stem = Path.GetFileNameWithoutExtension(clean).ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "COM1" or "COM2" or "COM3" or "LPT1" or "LPT2") clean = "_" + clean;
        return clean;
    }

    /// <summary>Guarda un adjunto en <paramref name="path"/> (se descarga el mensaje del servidor).</summary>
    public static async Task SaveAttachmentAsync(MailMessage msg, AttachmentInfo info, string path, CancellationToken ct = default)
    {
        var w = Worker(msg.AccountId) ?? throw new InvalidOperationException(L.T("La cuenta no está conectada."));
        var mime = await w.GetMimeAsync(msg, ct) ?? throw new InvalidOperationException(L.T("El mensaje ya no existe en el servidor."));
        var entities = AttachmentEntities(mime);
        // Por posición y, si no coincide el nombre (lista antigua), por nombre de archivo.
        MimeEntity? entity = info.Index < entities.Count && AttachmentName(entities[info.Index], info.Index) == info.FileName
            ? entities[info.Index]
            : entities.Select((e, i) => (e, i)).FirstOrDefault(x => AttachmentName(x.e, x.i) == info.FileName).e
              ?? (info.Index < entities.Count ? entities[info.Index] : null);
        if (entity == null) throw new InvalidOperationException(L.T("No se encontró el adjunto en el mensaje."));
        var tmp = path + ".descargando";
        await using (var fs = File.Create(tmp))
        {
            if (entity is MimePart { Content: not null } part) await part.Content.DecodeToAsync(fs, ct);
            else if (entity is MessagePart { Message: not null } mp) await mp.Message.WriteToAsync(fs, ct);
            else throw new InvalidOperationException(L.T("El adjunto está vacío."));
        }
        File.Move(tmp, path, overwrite: true); Helpers.AttachmentSafety.MarkFromInternet(path); // no deja archivos a medias si se corta la descarga
    }

    public static async Task<string> GetSourceAsync(MailMessage msg, CancellationToken ct = default)
    {
        var w = Worker(msg.AccountId) ?? throw new InvalidOperationException(L.T("La cuenta no está conectada."));
        var mime = await w.GetMimeAsync(msg, ct);
        if (mime == null) return "";
        using var ms = new MemoryStream();
        await mime.WriteToAsync(ms, ct);
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Sincroniza una carpeta concreta al abrirla (las no-Recibidos no tienen IDLE).</summary>
    public static Task SyncFolderAsync(int accountId, int folderId, int olderCount = 0) =>
        Worker(accountId)?.SyncFolderOnDemandAsync(folderId, olderCount) ?? Task.CompletedTask;

    public static Task AppendAsync(Account a, FolderKind kind, MimeMessage message, MessageFlags flags) =>
        Worker(a.Id)?.AppendAsync(kind, message, flags) ?? throw new InvalidOperationException(L.T("La cuenta no está conectada."));

    /// <summary>CCO de un borrador (no está en la caché: solo viene en el mensaje completo).</summary>
    public static async Task<(string Bcc, string? InReplyTo, string? References)> DraftHeadersAsync(MailMessage msg, CancellationToken ct = default)
    {
        var w = Worker(msg.AccountId) ?? throw new InvalidOperationException(L.T("La cuenta no está conectada."));
        var mime = await w.GetMimeAsync(msg, ct) ?? throw new InvalidOperationException(L.T("El borrador ya no está en el servidor."));
        return (mime.Bcc.ToString(), string.IsNullOrEmpty(mime.InReplyTo) ? null : $"<{mime.InReplyTo}>",
                mime.References.Count == 0 ? null : string.Join(' ', mime.References.Select(r => $"<{r}>")));
    }

    public static async Task SaveEmlAsync(MailMessage msg, string path, CancellationToken ct = default)
    {
        var w = Worker(msg.AccountId) ?? throw new InvalidOperationException(L.T("La cuenta no está conectada."));
        var mime = await w.GetMimeAsync(msg, ct) ?? throw new InvalidOperationException(L.T("El mensaje ya no está en el servidor."));
        await using var fs = File.Create(path);
        await mime.WriteToAsync(fs, ct);
    }

    /// <summary>Busca en todo el correo del servidor y guarda los resultados en la caché. Devuelve (nuevos, cuentas que fallaron).</summary>
    public static async Task<(int Added, List<string> Errors)> SearchServerAsync(string query, CancellationToken ct)
    {
        List<AccountWorker> all;
        lock (Workers) all = Workers.Values.ToList();
        var errors = new List<string>();
        var counts = await Task.WhenAll(all.Select(async w =>
        {
            try { return await Task.Run(() => w.SearchAsync(query, ct), ct); }
            catch (Exception ex) { lock (errors) errors.Add($"{w.Account.Email}: {MailConnection.Friendly(ex)}"); return 0; }
        }));
        return (counts.Sum(), errors);
    }
}

/// <summary>Conexión por cuenta: IDLE en Recibidos + conexión de comandos para acciones y descargas.</summary>
internal sealed class AccountWorker
{
    private const int InitialFetch = 200;
    public Account Account { get; set; }
    public SyncState State { get; private set; } = SyncState.Idle;
    public string? LastError { get; private set; }

    private readonly CancellationTokenSource _cts = new();
    private CancellationTokenSource? _idleDone;
    private CancellationTokenSource? _backoff;
    private volatile bool _changed;
    private Task? _loop;
    private readonly SemaphoreSlim _cmdLock = new(1, 1);
    private ImapClient? _cmd;
    private int _flushQueued;

    public AccountWorker(Account a) => Account = a;

    public void Start() => _loop = Task.Run(() => RunAsync(_cts.Token));

    public async Task StopAsync()
    {
        _cts.Cancel();
        try { if (_loop != null) await _loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        await _cmdLock.WaitAsync();
        try { _cmd?.Dispose(); _cmd = null; } finally { _cmdLock.Release(); }
        if (await _bgLock.WaitAsync(TimeSpan.FromSeconds(3)))
            try { _bg?.Dispose(); _bg = null; } finally { _bgLock.Release(); }
        else _bg?.Dispose(); // una sincronización larga en curso: se corta la conexión
    }

    public void Wake()
    {
        _changed = true;
        try { _idleDone?.Cancel(); } catch { }
        try { _backoff?.Cancel(); } catch { }
    }

    private void SetState(SyncState s, string? error = null)
    {
        State = s;
        LastError = error;
        MailService.RaiseState();
    }

    // ---------- Bucle principal: conectar → sincronizar → IDLE → repetir ----------

    private async Task RunAsync(CancellationToken ct)
    {
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                SetState(SyncState.Syncing);
                using var client = await MailConnection.ConnectImapAsync(Account, ct);
                // Recibidos primero (es lo que el usuario espera ver); la lista de carpetas y sus contadores, después.
                // Solo en la primera conexión de la cuenta hace falta la lista antes, para conocer Recibidos.
                var inboxRow = GetFolderRow(FolderKind.Inbox);
                if (inboxRow == null) { await SyncFolderListAsync(client, ct); inboxRow = GetFolderRow(FolderKind.Inbox); }
                await FlushPendingAsync(client, ct);
                if (inboxRow != null) await SyncFolderAsync(client, client.Inbox, inboxRow, notify: true, 0, ct);
                SetState(SyncState.Synced);
                await SyncFolderListAsync(client, ct);
                UpdateLastSync();
                failures = 0;
                SetState(SyncState.Synced);
                StartBackgroundFolderSync(); // el resto de carpetas, sin retrasar el IDLE de Recibidos

                var inbox = client.Inbox;
                if (!inbox.IsOpen) await inbox.OpenAsync(FolderAccess.ReadOnly, ct);
                void OnChange(object? s, EventArgs e) { _changed = true; try { _idleDone?.Cancel(); } catch { } }
                inbox.CountChanged += OnChange;
                inbox.MessageExpunged += OnChange;
                inbox.MessageFlagsChanged += OnChange;
                try
                {
                    var lastFull = DateTime.UtcNow;
                    while (!ct.IsCancellationRequested && client.IsConnected)
                    {
                        var previous = _idleDone;
                        _idleDone = new CancellationTokenSource(TimeSpan.FromMinutes(9));
                        previous?.Dispose(); // cada ciclo crea un temporizador: se libera el anterior
                        if (client.Capabilities.HasFlag(ImapCapabilities.Idle))
                            await client.IdleAsync(_idleDone.Token, ct);
                        else
                        {
                            // Servidor sin IDLE: consulta cada 90 s.
                            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _idleDone.Token);
                            try { await Task.Delay(TimeSpan.FromSeconds(90), linked.Token); } catch (OperationCanceledException) { }
                            await client.NoOpAsync(ct);
                        }
                        ct.ThrowIfCancellationRequested();
                        bool periodic = DateTime.UtcNow - lastFull > TimeSpan.FromMinutes(9);
                        if (_changed || periodic)
                        {
                            _changed = false;
                            SetState(SyncState.Syncing);
                            await FlushPendingAsync(client, ct);
                            if (inboxRow != null) await SyncFolderAsync(client, inbox, GetFolderRow(FolderKind.Inbox) ?? inboxRow, notify: true, 0, ct);
                            if (periodic) { await SyncFolderListAsync(client, ct); lastFull = DateTime.UtcNow; StartBackgroundFolderSync(); }
                            UpdateLastSync();
                            SetState(SyncState.Synced);
                        }
                    }
                }
                finally
                {
                    inbox.CountChanged -= OnChange;
                    inbox.MessageExpunged -= OnChange;
                    inbox.MessageFlagsChanged -= OnChange;
                }
                try { await client.DisconnectAsync(true, CancellationToken.None); } catch { }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                failures++;
                SetState(SyncState.Offline, MailConnection.Friendly(ex));
                // Reintento con espera creciente; se despierta antes si vuelve la red o se pulsa "Sincronizar ahora".
                var wait = TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(failures, 6))));
                _backoff?.Dispose();
                _backoff = CancellationTokenSource.CreateLinkedTokenSource(ct);
                try { await Task.Delay(wait, _backoff.Token); } catch (OperationCanceledException) { }
            }
        }
    }

    private void UpdateLastSync()
    {
        using var db = new MailDbContext();
        var a = db.Accounts.Find(Account.Id);
        if (a != null) { a.LastSyncUtc = DateTime.UtcNow; db.SaveChanges(); }
    }

    private MailFolder? GetFolderRow(FolderKind kind)
    {
        using var db = new MailDbContext();
        return db.Folders.AsNoTracking().FirstOrDefault(f => f.AccountId == Account.Id && f.Kind == kind);
    }

    // ---------- Carpetas ----------

    private async Task SyncFolderListAsync(ImapClient client, CancellationToken ct)
    {
        var ns = client.PersonalNamespaces.Count > 0 ? client.PersonalNamespaces[0] : new FolderNamespace('/', "");
        var remote = (await client.GetFoldersAsync(ns, StatusItems.None, false, ct))
            .Where(f => !f.Attributes.HasFlag(FolderAttributes.NoSelect) && !f.Attributes.HasFlag(FolderAttributes.NonExistent))
            .ToList();
        if (!remote.Any(f => f.FullName == client.Inbox.FullName)) remote.Insert(0, client.Inbox);

        using var db = new MailDbContext();
        var local = await db.Folders.Where(f => f.AccountId == Account.Id).ToListAsync(ct);
        bool changed = false;
        foreach (var rf in remote)
        {
            var kind = KindOf(rf, client.Inbox);
            var row = local.FirstOrDefault(l => l.FullName == rf.FullName);
            if (row == null)
            {
                db.Folders.Add(new MailFolder
                {
                    AccountId = Account.Id, FullName = rf.FullName, Kind = kind,
                    DisplayName = DisplayName(kind, rf.Name), NotificationsEnabled = kind == FolderKind.Inbox
                });
                changed = true;
            }
            else if (row.Kind != kind) { row.Kind = kind; row.DisplayName = DisplayName(kind, rf.Name); changed = true; }
        }
        foreach (var gone in local.Where(l => remote.All(r => r.FullName != l.FullName)))
        {
            await db.Messages.Where(m => m.FolderId == gone.Id).ExecuteDeleteAsync(ct);
            db.Folders.Remove(gone);
            changed = true;
        }
        await db.SaveChangesAsync(ct);

        // Contadores de no leídos de todas las carpetas (STATUS)
        foreach (var rf in remote)
        {
            try
            {
                if (rf.IsOpen) continue;
                await rf.StatusAsync(StatusItems.Unread | StatusItems.Count, ct);
                var row = await db.Folders.FirstOrDefaultAsync(f => f.AccountId == Account.Id && f.FullName == rf.FullName, ct);
                if (row != null && (row.UnreadCount != rf.Unread || row.TotalCount != rf.Count))
                {
                    row.UnreadCount = rf.Unread; row.TotalCount = rf.Count; changed = true;
                }
            }
            catch { /* algunos servidores no permiten STATUS en ciertas carpetas */ }
        }
        await db.SaveChangesAsync(ct);
        if (changed) MailService.RaiseFoldersChanged();
    }

    private static FolderKind KindOf(IMailFolder f, IMailFolder inbox)
    {
        if (f.FullName == inbox.FullName) return FolderKind.Inbox;
        var a = f.Attributes;
        if (a.HasFlag(FolderAttributes.Sent)) return FolderKind.Sent;
        if (a.HasFlag(FolderAttributes.Drafts)) return FolderKind.Drafts;
        if (a.HasFlag(FolderAttributes.Trash)) return FolderKind.Trash;
        if (a.HasFlag(FolderAttributes.Junk)) return FolderKind.Spam;
        if (a.HasFlag(FolderAttributes.Archive)) return FolderKind.Archive;
        if (a.HasFlag(FolderAttributes.Flagged)) return FolderKind.Flagged;
        if (a.HasFlag(FolderAttributes.All)) return FolderKind.All;
        // Servidores sin SPECIAL-USE: por nombre
        var n = f.Name.ToLowerInvariant();
        if (n is "sent" or "sent items" or "sent messages" or "enviados" or "elementos enviados") return FolderKind.Sent;
        if (n is "drafts" or "borradores") return FolderKind.Drafts;
        if (n is "trash" or "deleted" or "deleted items" or "papelera" or "elementos eliminados") return FolderKind.Trash;
        if (n is "spam" or "junk" or "junk e-mail" or "junk email" or "correo no deseado") return FolderKind.Spam;
        if (n is "archive" or "archivo" or "archivados") return FolderKind.Archive;
        return FolderKind.Other;
    }

    private static string DisplayName(FolderKind k, string name) => k switch
    {
        FolderKind.Inbox => "Recibidos",
        FolderKind.Sent => "Enviados",
        FolderKind.Drafts => "Borradores",
        FolderKind.Archive => "Archivo",
        FolderKind.Spam => "Spam",
        FolderKind.Trash => "Papelera",
        FolderKind.Flagged => "Destacados",
        FolderKind.All => "Todos",
        _ => name
    };

    // ---------- Mensajes de una carpeta ----------

    private async Task SyncFolderAsync(ImapClient client, IMailFolder folder, MailFolder row, bool notify, int olderCount, CancellationToken ct)
    {
        if (!folder.IsOpen) await folder.OpenAsync(FolderAccess.ReadOnly, ct);

        using var db = new MailDbContext();
        var f = await db.Folders.FirstAsync(x => x.Id == row.Id, ct);
        bool firstSync = f.HighestUid == 0;
        if (f.UidValidity != folder.UidValidity)
        {
            // UIDVALIDITY cambió: la caché de esa carpeta ya no sirve.
            await db.Messages.Where(m => m.FolderId == f.Id).ExecuteDeleteAsync(ct);
            f.UidValidity = folder.UidValidity;
            f.HighestUid = 0;
            firstSync = true;
        }

        // 1) Mensajes nuevos (UID > el más alto conocido). En la primera sincronización, los más recientes.
        IList<UniqueId> newUids;
        if (firstSync)
        {
            var all = await folder.SearchAsync(SearchQuery.All, ct);
            newUids = all.OrderBy(u => u.Id).TakeLast(InitialFetch).ToList();
        }
        else
        {
            var range = new UniqueIdRange(new UniqueId(f.UidValidity, f.HighestUid + 1), UniqueId.MaxValue);
            newUids = (await folder.SearchAsync(SearchQuery.Uids(range), ct)).Where(u => u.Id > f.HighestUid).ToList();
        }

        // Historial más antiguo ("Cargar más")
        if (olderCount > 0)
        {
            var minLocal = await db.Messages.Where(m => m.FolderId == f.Id && !m.Sparse).Select(m => (uint?)m.Uid).MinAsync(ct) ?? uint.MaxValue; // sin contar los sueltos de búsquedas
            if (minLocal > 1)
            {
                var range = new UniqueIdRange(UniqueId.MinValue, new UniqueId(f.UidValidity, minLocal - 1));
                var older = (await folder.SearchAsync(SearchQuery.Uids(range), ct)).Where(u => u.Id < minLocal)
                    .OrderBy(u => u.Id).TakeLast(olderCount);
                newUids = newUids.Concat(older).ToList();
            }
        }

        var added = new List<MailMessage>();
        foreach (var chunk in newUids.Chunk(50))
        {
            var summaries = await folder.FetchAsync(chunk, SummaryRequest, ct);
            var existing = (await db.Messages.Where(m => m.FolderId == f.Id && chunk.Select(c => c.Id).Contains(m.Uid))
                .Select(m => m.Uid).ToListAsync(ct)).ToHashSet();
            foreach (var s in summaries)
            {
                if (existing.Contains(s.UniqueId.Id)) continue;
                var m = FromSummary(s, Account.Id, f.Id);
                // Algunos servidores no devuelven vista previa en mensajes de solo texto: leemos el inicio del cuerpo.
                // Solo para correos que llegan (pocos): en la carga inicial de una carpeta grande serían
                // cientos de peticiones y la sincronización agotaba el tiempo.
                if (string.IsNullOrEmpty(m.Preview) && s.TextBody != null && newUids.Count <= 30)
                {
                    try
                    {
                        if (await folder.GetBodyPartAsync(s.UniqueId, s.TextBody, ct) is TextPart tp)
                        {
                            m.Preview = Helpers.TextUtil.CleanPreview(tp.Text);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { App.Trace("Vista previa: " + ex.Message); }
                }
                db.Messages.Add(m);
                added.Add(m);
            }
        }
        if (newUids.Count > 0) f.HighestUid = Math.Max(f.HighestUid, newUids.Max(u => u.Id));

        // 2) Cambios hechos desde otros dispositivos: flags y borrados de lo que ya tenemos en caché.
        var noLongerUnread = new List<long>();
        bool flagsChanged = false;
        // Lo que el usuario acaba de cambiar y aún no se ha enviado manda sobre lo que diga el servidor.
        var pendingUids = (await db.PendingActions.Where(p => p.AccountId == Account.Id && p.FolderFullName == f.FullName).Select(p => p.Uid).ToListAsync(ct)).ToHashSet();
        if (!firstSync)
        {
            // (los recién añadidos aún no están guardados, así que la consulta no los incluye)
            var locals = await db.Messages.Where(m => m.FolderId == f.Id)
                .OrderByDescending(m => m.Uid).Take(1000).ToListAsync(ct);
            if (locals.Count > 0)
            {
                var uids = locals.Select(l => new UniqueId(f.UidValidity, l.Uid)).ToList();
                var flags = await folder.FetchAsync(uids, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, ct);
                var byUid = flags.ToDictionary(x => x.UniqueId.Id);
                foreach (var l in locals)
                {
                    if (!byUid.TryGetValue(l.Uid, out var s))
                    {
                        if (!l.IsRead) noLongerUnread.Add(l.Id);
                        db.Messages.Remove(l);
                        flagsChanged = true;
                        continue;
                    }
                    if (pendingUids.Contains(l.Uid)) continue;
                    var fl = s.Flags ?? MessageFlags.None;
                    bool read = fl.HasFlag(MessageFlags.Seen), star = fl.HasFlag(MessageFlags.Flagged);
                    if (read != l.IsRead || star != l.IsFlagged)
                    {
                        if (read && !l.IsRead) noLongerUnread.Add(l.Id);
                        l.IsRead = read; l.IsFlagged = star;
                        flagsChanged = true;
                    }
                }
            }
        }

        if (f.Kind == FolderKind.Inbox) await ClassifyOldAsync(db, folder, f, ct);

        // 3) Contador de no leídos real del servidor
        try { f.UnreadCount = (await folder.SearchAsync(SearchQuery.NotSeen, ct)).Count; f.TotalCount = folder.Count; } catch { }
        await db.SaveChangesAsync(ct);

        if (added.Count > 0 && notify && !firstSync)
        {
            // Solo avisamos de lo realmente nuevo (no del historial ni de "cargar más").
            var fresh = added.Where(m => !m.IsRead && m.Uid > row.HighestUid && m.Date > DateTimeOffset.Now.AddDays(-2))
                .OrderByDescending(m => m.Date).ToList();
            App.Trace($"{Account.Email}/{f.FullName}: {added.Count} añadidos, {fresh.Count} para notificar (HighestUid previo {row.HighestUid})");
            if (fresh.Count > 0) fresh = await MailRules.ApplyAsync(fresh);
            if (fresh.Count > 0) MailService.RaiseNew(Account, fresh);
        }
        MailService.RaiseNoLongerUnread(noLongerUnread);
        if (added.Count > 0 || flagsChanged || firstSync) MailService.RaiseFolderChanged(Account.Id, f.Id);
        MailService.RaiseFoldersChanged();
    }

    private static readonly FetchRequest SummaryRequest = new(MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope |
        MessageSummaryItems.Flags | MessageSummaryItems.BodyStructure | MessageSummaryItems.PreviewText |
        MessageSummaryItems.References | MessageSummaryItems.InternalDate, new[] { HeaderId.ListUnsubscribe, HeaderId.Precedence });

    /// <summary>Clasifica (una sola vez) los correos guardados antes de que existieran las pestañas.</summary>
    private static async Task ClassifyOldAsync(MailDbContext db, IMailFolder folder, MailFolder f, CancellationToken ct)
    {
        var old = await db.Messages.Where(m => m.FolderId == f.Id && m.Category < 0).OrderByDescending(m => m.Uid).Take(500).ToListAsync(ct);
        if (old.Count == 0) return;
        try
        {
            var heads = await folder.FetchAsync(old.Select(o => new UniqueId(f.UidValidity, o.Uid)).ToList(),
                new FetchRequest(MessageSummaryItems.UniqueId, new[] { HeaderId.ListUnsubscribe, HeaderId.Precedence }), ct);
            var byUid = heads.ToDictionary(h => h.UniqueId.Id, h => h.Headers);
            foreach (var o in old) if (db.Entry(o).State != EntityState.Deleted) o.Category = MailRules.Classify(o.FromAddress, byUid.GetValueOrDefault(o.Uid));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { App.Trace("Clasificar: " + ex.Message); }
    }

    /// <summary>Búsqueda en el servidor: en «Todos» si existe (Gmail) o en cada carpeta.</summary>
    public async Task<int> SearchAsync(string query, CancellationToken ct)
    {
        List<MailFolder> rows;
        using (var db = new MailDbContext()) rows = await db.Folders.AsNoTracking().Where(f => f.AccountId == Account.Id).ToListAsync(ct);
        var allMail = rows.Where(f => f.Kind == FolderKind.All).Take(1).ToList();
        if (allMail.Count > 0) rows = allMail;
        else rows = rows.Where(f => f.Kind is not (FolderKind.Spam or FolderKind.Trash or FolderKind.Flagged)).ToList();
        return await WithCommandClientAsync(async c =>
        {
            int added = 0;
            foreach (var row in rows)
            {
                var folder = await c.GetFolderAsync(row.FullName, ct);
                if (!folder.IsOpen) await folder.OpenAsync(FolderAccess.ReadOnly, ct);
                if (row.UidValidity != folder.UidValidity) continue; // carpeta aún sin sincronizar
                var q = c.Capabilities.HasFlag(ImapCapabilities.GMailExt1) ? SearchQuery.GMailRawSearch(query) : ServerQuery(query);
                var uids = (await folder.SearchAsync(q, ct)).OrderByDescending(u => u.Id).Take(100).ToList();
                if (uids.Count == 0) continue;
                using var db = new MailDbContext();
                var ids = uids.Select(u => u.Id).ToList();
                var known = (await db.Messages.Where(m => m.FolderId == row.Id && ids.Contains(m.Uid)).Select(m => m.Uid).ToListAsync(ct)).ToHashSet();
                // Los que aún no ha visto la sincronización normal (más nuevos) los traerá ella.
                var missing = uids.Where(u => !known.Contains(u.Id) && u.Id <= row.HighestUid).ToList();
                if (missing.Count == 0) continue;
                foreach (var s in await folder.FetchAsync(missing, SummaryRequest, ct))
                {
                    var m = FromSummary(s, Account.Id, row.Id);
                    m.Sparse = true;
                    db.Messages.Add(m);
                    added++;
                }
                await db.SaveChangesAsync(ct);
            }
            return added;
        }, ct);
    }

    private static SearchQuery ServerQuery(string text)
    {
        SearchQuery q = SearchQuery.All;
        foreach (var t in ViewModels.MainViewModel.Tokenize(text))
        {
            SearchQuery part;
            if (t.StartsWith("from:", StringComparison.OrdinalIgnoreCase)) part = SearchQuery.FromContains(t[5..]);
            else if (t.StartsWith("subject:", StringComparison.OrdinalIgnoreCase)) part = SearchQuery.SubjectContains(t[8..]);
            else if (t.Equals("is:unread", StringComparison.OrdinalIgnoreCase)) part = SearchQuery.NotSeen;
            else if (t.Equals("is:starred", StringComparison.OrdinalIgnoreCase)) part = SearchQuery.Flagged;
            else if (t.Equals("has:attachment", StringComparison.OrdinalIgnoreCase)) continue; // IMAP no puede: se filtra en local
            else if (t.StartsWith("after:", StringComparison.OrdinalIgnoreCase) && DateTime.TryParse(t[6..], out var d)) part = SearchQuery.SentSince(d);
            else part = SearchQuery.SubjectContains(t).Or(SearchQuery.FromContains(t)).Or(SearchQuery.BodyContains(t));
            q = q.And(part);
        }
        return q;
    }

    private static MailMessage FromSummary(IMessageSummary s, int accountId, int folderId)
    {
        var env = s.Envelope;
        var from = env?.From?.Mailboxes.FirstOrDefault();
        string root = s.References is { Count: > 0 } refs ? refs[0] : env?.InReplyTo ?? env?.MessageId ?? "";
        var fl = s.Flags ?? MessageFlags.None;
        var preview = Helpers.TextUtil.CleanPreview(s.PreviewText);
        var date = env?.Date ?? s.InternalDate ?? DateTimeOffset.Now;
        return new MailMessage
        {
            AccountId = accountId, FolderId = folderId, Uid = s.UniqueId.Id,
            MessageId = env?.MessageId ?? "", ThreadKey = root,
            Subject = string.IsNullOrWhiteSpace(env?.Subject) ? "(sin asunto)" : env!.Subject,
            FromName = string.IsNullOrWhiteSpace(from?.Name) ? (from?.Address ?? "") : from!.Name,
            FromAddress = from?.Address ?? "",
            To = env?.To?.ToString() ?? "", Cc = env?.Cc?.ToString() ?? "",
            ReplyTo = env?.ReplyTo?.Mailboxes.FirstOrDefault()?.Address ?? "",
            Date = date, DateTicks = date.UtcTicks, Category = MailRules.Classify(from?.Address ?? "", s.Headers),
            Preview = preview,
            IsRead = fl.HasFlag(MessageFlags.Seen), IsFlagged = fl.HasFlag(MessageFlags.Flagged),
            HasAttachments = s.Attachments?.Any() == true
        };
    }

    // ---------- Conexión de comandos (acciones, cuerpos, adjuntos) ----------

    // Dos conexiones: la interactiva (abrir correos, adjuntos, acciones) nunca espera a la de sincronización
    // de carpetas en segundo plano, que puede tardar minutos en carpetas grandes.
    private readonly SemaphoreSlim _bgLock = new(1, 1);
    private ImapClient? _bg;

    private Task<T> WithCommandClientAsync<T>(Func<ImapClient, Task<T>> action, CancellationToken ct) =>
        WithClientAsync(action, ct, background: false);

    private async Task<T> WithClientAsync<T>(Func<ImapClient, Task<T>> action, CancellationToken ct, bool background)
    {
        var gate = background ? _bgLock : _cmdLock;
        await gate.WaitAsync(ct);
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                var client = background ? _bg : _cmd;
                try
                {
                    if (client == null || !client.IsConnected || !client.IsAuthenticated)
                    {
                        client?.Dispose();
                        client = await MailConnection.ConnectImapAsync(Account, ct);
                        if (background) _bg = client; else _cmd = client;
                    }
                    return await action(client);
                }
                catch (Exception) when (attempt == 0 && !ct.IsCancellationRequested && (client == null || !client.IsConnected))
                {
                    // Conexión caída (suspensión, cambio de red…): un reintento con conexión nueva.
                    client?.Dispose();
                    if (background) _bg = null; else _cmd = null;
                }
            }
        }
        finally { gate.Release(); }
    }

    public async Task<MimeMessage?> GetMimeAsync(MailMessage msg, CancellationToken ct)
    {
        string? folderName;
        using (var db = new MailDbContext())
            folderName = await db.Folders.Where(f => f.Id == msg.FolderId).Select(f => f.FullName).FirstOrDefaultAsync(ct);
        if (folderName == null) return null;
        return await WithCommandClientAsync(async c =>
        {
            var folder = await c.GetFolderAsync(folderName, ct);
            if (!folder.IsOpen) await folder.OpenAsync(FolderAccess.ReadOnly, ct);
            try
            {
                return await folder.GetMessageAsync(new UniqueId(folder.UidValidity, msg.Uid), ct); // BODY.PEEK: no marca como leído
            }
            catch (MessageNotFoundException)
            {
                // Gmail no entrega mensajes que llegaron después de abrir la carpeta en esta conexión:
                // se vuelve a seleccionar la carpeta (refresca su estado) y se reintenta una vez.
                await folder.OpenAsync(FolderAccess.ReadOnly, ct);
                return await folder.GetMessageAsync(new UniqueId(folder.UidValidity, msg.Uid), ct);
            }
        }, ct);
    }

    private int _bgSyncRunning;

    /// <summary>
    /// Sincroniza en segundo plano todas las carpetas que no son Recibidos (Enviados, Destacados, etiquetas…)
    /// por la conexión de comandos, para que estén listas al abrirlas.
    /// </summary>
    private void StartBackgroundFolderSync()
    {
        if (Interlocked.Exchange(ref _bgSyncRunning, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                List<MailFolder> rows;
                using (var db = new MailDbContext())
                    rows = await db.Folders.AsNoTracking()
                        .Where(f => f.AccountId == Account.Id && f.Kind != FolderKind.Inbox).ToListAsync();
                // Primero las que más se usan; "Todos" (muy grande en Gmail) al final.
                foreach (var r in rows.OrderBy(f => f.Kind switch { FolderKind.Flagged => 0, FolderKind.Sent => 1, FolderKind.All => 9, _ => 5 }))
                {
                    if (_cts.IsCancellationRequested) break;
                    try { await SyncFolderOnDemandAsync(r.Id, 0); }
                    catch (Exception ex) { App.Trace($"Sincronizar {r.FullName}: {MailConnection.Friendly(ex)}"); }
                }
            }
            catch { }
            finally { Interlocked.Exchange(ref _bgSyncRunning, 0); }
        });
    }

    public async Task SyncFolderOnDemandAsync(int folderId, int olderCount)
    {
        MailFolder? row;
        using (var db = new MailDbContext()) row = await db.Folders.AsNoTracking().FirstOrDefaultAsync(f => f.Id == folderId);
        if (row == null) return;
        // Por la conexión de fondo: no bloquea abrir correos ni descargar adjuntos.
        await WithClientAsync(async c =>
        {
            var folder = await c.GetFolderAsync(row.FullName, _cts.Token);
            await SyncFolderAsync(c, folder, row, notify: false, olderCount, _cts.Token);
            return true;
        }, _cts.Token, background: true);
    }

    public async Task AppendAsync(FolderKind kind, MimeMessage message, MessageFlags flags)
    {
        var row = GetFolderRow(kind) ?? throw new InvalidOperationException(kind == FolderKind.Drafts ? L.T("la cuenta no tiene carpeta Borradores") : L.T("la cuenta no tiene esa carpeta"));
        await WithCommandClientAsync(async c =>
        {
            var folder = await c.GetFolderAsync(row.FullName, _cts.Token);
            await folder.AppendAsync(new AppendRequest(message, flags), _cts.Token);
            return true;
        }, _cts.Token);
    }

    public void RequestFlush()
    {
        if (Interlocked.Exchange(ref _flushQueued, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(300); // agrupa acciones en lote
            Interlocked.Exchange(ref _flushQueued, 0);
            try { await WithCommandClientAsync(async c => { await FlushPendingAsync(c, _cts.Token); return true; }, _cts.Token); }
            catch { /* sin conexión: se reintenta al reconectar */ }
        });
    }

    /// <summary>Envía al servidor la cola de acciones pendientes (hechas sin conexión o en lote).</summary>
    private async Task FlushPendingAsync(ImapClient client, CancellationToken ct)
    {
        await _flushLock.WaitAsync(ct); // dos conexiones no deben enviar la misma cola a la vez
        try { await FlushPendingCoreAsync(client, ct); }
        finally { _flushLock.Release(); }
    }

    private readonly SemaphoreSlim _flushLock = new(1, 1);

    private async Task FlushPendingCoreAsync(ImapClient client, CancellationToken ct)
    {
        using var db = new MailDbContext();
        var pending = await db.PendingActions.Where(p => p.AccountId == Account.Id).OrderBy(p => p.Id).ToListAsync(ct);
        if (pending.Count == 0) return;
        var trash = GetFolderRow(FolderKind.Trash);

        foreach (var group in pending.GroupBy(p => p.FolderFullName))
        {
            IMailFolder folder;
            try
            {
                folder = await client.GetFolderAsync(group.Key, ct);
                await folder.OpenAsync(FolderAccess.ReadWrite, ct);
            }
            catch (FolderNotFoundException) { db.PendingActions.RemoveRange(group); continue; }

            foreach (var p in group)
            {
                var uid = new UniqueId(folder.UidValidity, p.Uid);
                try
                {
                    switch (p.Kind)
                    {
                        case MailActionKind.MarkRead: await folder.AddFlagsAsync(uid, MessageFlags.Seen, true, ct); break;
                        case MailActionKind.MarkUnread: await folder.RemoveFlagsAsync(uid, MessageFlags.Seen, true, ct); break;
                        case MailActionKind.Flag: await folder.AddFlagsAsync(uid, MessageFlags.Flagged, true, ct); break;
                        case MailActionKind.Unflag: await folder.RemoveFlagsAsync(uid, MessageFlags.Flagged, true, ct); break;
                        case MailActionKind.Move:
                            var dest = await client.GetFolderAsync(p.Argument!, ct);
                            await folder.MoveToAsync(uid, dest, ct);
                            break;
                        case MailActionKind.Delete:
                            if (trash != null && trash.FullName != folder.FullName)
                                await folder.MoveToAsync(uid, await client.GetFolderAsync(trash.FullName, ct), ct);
                            else
                            {
                                await folder.AddFlagsAsync(uid, MessageFlags.Deleted, true, ct);
                                if (client.Capabilities.HasFlag(ImapCapabilities.UidPlus)) await folder.ExpungeAsync(new[] { uid }, ct);
                                else await folder.ExpungeAsync(ct);
                            }
                            break;
                    }
                    db.PendingActions.Remove(p);
                }
                catch (Exception) when (!ct.IsCancellationRequested && client.IsConnected)
                {
                    if (++p.Attempts < 5) continue;
                    db.PendingActions.Remove(p); // acción imposible (mensaje ya no existe, carpeta de destino borrada…)
                    // Si era mover o borrar, el correo sigue en el servidor: que la próxima sincronización lo vuelva a mostrar.
                    if (p.Kind is MailActionKind.Move or MailActionKind.Delete &&
                        await db.Folders.FirstOrDefaultAsync(x => x.AccountId == Account.Id && x.FullName == p.FolderFullName, ct) is { } fr && fr.HighestUid >= p.Uid)
                        fr.HighestUid = p.Uid > 1 ? p.Uid - 1 : 1;
                }
            }
            await db.SaveChangesAsync(ct);
        }
        await db.SaveChangesAsync(ct);
    }
}
