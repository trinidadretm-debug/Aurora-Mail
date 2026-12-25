#if DEBUG
using System.Net;
using System.Text;
using AuroraMail.Data;
using AuroraMail.Helpers;
using AuroraMail.Models;
using AuroraMail.Services;
using MailKit;
using MailKit.Net.Imap;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using MailService = AuroraMail.Services.MailService;

namespace AuroraMail;

/// <summary>
/// Pruebas de extremo a extremo contra GreenMail (tools\start-test-mailserver.ps1). Solo en compilaciones de desarrollo:
/// AURORA_PROFILE=prueba AuroraMail.exe --selftest
/// </summary>
internal static class SelfTest
{
    private static readonly StringBuilder Out = new();
    private static int _failed;

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (!ok) _failed++;
        Out.AppendLine($"{(ok ? "OK  " : "FALLO")} {name}{(detail == null ? "" : " · " + detail)}");
        File.WriteAllText(Path.Combine(AppPaths.DataDir, "selftest.txt"), Out + (Done ? $"FIN fallos={_failed}\n" : ""));
    }
    private static bool Done;

    private static async Task<bool> Until(Func<Task<bool>> f, int seconds = 25)
    {
        for (int i = 0; i < seconds * 4; i++) { try { if (await f()) return true; } catch { } await Task.Delay(250); }
        return false;
    }
    private static T Db<T>(Func<MailDbContext, T> f) { using var db = new MailDbContext(); return f(db); }

    public static async Task RunAsync()
    {
        if (AppPaths.Profile == null) return; // nunca sobre los datos reales
        try { await RunCoreAsync(); } catch (Exception ex) { Check("Excepción", false, ex.ToString()); }
        VpnService.Shutdown();
        Done = true;
        Check("Terminado", true);
        Environment.Exit(_failed);
    }

    private static MimeMessage Mail(string fromName, string from, string subject, string html, Action<BodyBuilder>? more = null, string? inReplyTo = null)
    {
        var m = new MimeMessage();
        m.From.Add(new MailboxAddress(fromName, from)); m.To.Add(new MailboxAddress("Demo", "demo@aurora.test"));
        m.Subject = subject;
        var b = new BodyBuilder { HtmlBody = html };
        more?.Invoke(b);
        m.Body = b.ToMessageBody();
        if (inReplyTo != null) { m.InReplyTo = inReplyTo; m.References.Add(inReplyTo); }
        return m;
    }

    private static async Task Deliver(params MimeMessage[] msgs)
    {
        using var s = new MailKit.Net.Smtp.SmtpClient();
        await s.ConnectAsync("127.0.0.1", 3025, MailKit.Security.SecureSocketOptions.None);
        foreach (var m in msgs) await s.SendAsync(m);
        await s.DisconnectAsync(true);
    }

    private static async Task<List<MimeMessage>> InboxOf(string user, string pass, string folder = "INBOX")
    {
        using var c = new ImapClient();
        await c.ConnectAsync("127.0.0.1", 3143, MailKit.Security.SecureSocketOptions.None);
        await c.AuthenticateAsync(user, pass);
        var f = await c.GetFolderAsync(folder);
        await f.OpenAsync(FolderAccess.ReadOnly);
        var list = new List<MimeMessage>();
        for (int i = 0; i < f.Count; i++) list.Add(await f.GetMessageAsync(i));
        await c.DisconnectAsync(true);
        return list;
    }

    private static async Task RunCoreAsync()
    {
        // ---------- Sin red ----------
        Check("Enlace: texto distinto del destino", LinkSafety.Suspicious(new Uri("https://evil.example/x"), "<a href=\"https://evil.example/x\">www.banco.com.do</a>") != null);
        Check("Enlace: mismo dominio no avisa", LinkSafety.Suspicious(new Uri("https://click.banco.com.do/x"), "<a href='https://click.banco.com.do/x'>banco.com.do</a>") == null);
        Check("Enlace: IP y usuario@", LinkSafety.Suspicious(new Uri("http://10.0.0.1/"), null) != null && LinkSafety.Suspicious(new Uri("https://banco.com@evil.example/"), null) != null);
        var strip = LinkSafety.StripActive("<meta http-equiv=refresh content='0;url=x'><script>a</script><p>hola</p><iframe src=x></iframe><form action=x><b>b</b></form>");
        Check("Limpieza de etiquetas activas", strip == "<p>hola</p><b>b</b>", strip);
        Check("Adjuntos peligrosos", AttachmentSafety.IsDangerous("factura.pdf.exe") && AttachmentSafety.IsDangerous("a.JS ") && !AttachmentSafety.IsDangerous("a.pdf"));
        var ics = IcsParser.Parse("BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:1\r\nSUMMARY:Reunión\\, equipo\r\nDTSTART;TZID=America/Santo_Domingo:20270110T090000\r\nDURATION:PT30M\r\nBEGIN:VALARM\r\nDESCRIPTION:x\r\nEND:VALARM\r\nEND:VEVENT\r\nEND:VCALENDAR");
        Check("Invitación .ics", ics.Count == 1 && ics[0].Title == "Reunión, equipo" && ics[0].StartUtc.Hour == 13 && (ics[0].EndUtc - ics[0].StartUtc).TotalMinutes == 30 && ics[0].Notes == "");
        Check("País por nombre", VpnService.GuessCountry("wg-NL-FREE-12.conf", "") == "NL" && VpnService.GuessCountry("x.conf", "# US-FREE#3") == "US" && VpnService.GuessCountry("casa-RD.conf", "") == "DO" && VpnService.GuessCountry("República Dominicana.conf", "") == "DO");
        var norm = VpnService.Normalize("[Interface]\nPrivateKey = a\nAddress = 10.2.0.2/32\nPostUp = calc.exe\n[Peer]\nPublicKey = b\nEndpoint = 1.2.3.4:51820\n[Socks5]\nBindAddress = 0.0.0.0:1");
        Check("Conf VPN: solo claves conocidas", !norm.Contains("calc") && !norm.Contains("Socks5") && norm.Contains("AllowedIPs"));
        bool bad = false; try { VpnService.Normalize("hola"); } catch (FormatException) { bad = true; }
        Check("Conf VPN no válida se rechaza", bad);

        // Con AURORA_SETUP=<instalador firmado> se comprueba también la actualización (necesita internet).
        if (Environment.GetEnvironmentVariable("AURORA_SETUP") is { Length: > 0 } setup)
        {
            Check("Actualización: la publicada se lee y no es más nueva", await UpdateService.CheckAsync() == null);
            Check("Actualización: acepta el instalador auténtico", UpdateService.SignedByPublisher(setup));
            Directory.CreateDirectory(AppPaths.TempDir);
            var fake = Path.Combine(AppPaths.TempDir, "alterado.exe");
            var bytes = await File.ReadAllBytesAsync(setup);
            bytes[bytes.Length / 2] ^= 0xFF;
            await File.WriteAllBytesAsync(fake, bytes);
            Check("Actualización: rechaza uno alterado", !UpdateService.SignedByPublisher(fake));
            File.Delete(fake);
        }

        // ---------- Cuenta y sincronización ----------
        using (var c = new ImapClient())
        {
            await c.ConnectAsync("127.0.0.1", 3143, MailKit.Security.SecureSocketOptions.None);
            await c.AuthenticateAsync("demo@aurora.test", "demo123");
            var root = c.GetFolder(c.PersonalNamespaces[0]);
            foreach (var n in new[] { "Sent", "Drafts", "Trash", "Junk", "Archive", "Facturas" }) try { await root.CreateAsync(n, true); } catch { }
            await c.DisconnectAsync(true);
        }
        var evil = "<script>window.chrome&&chrome.webview.postMessage('send')</script><img src=x onerror=\"chrome.webview.postMessage('send')\"><meta http-equiv=refresh content='0;url=https://example.com'><p>Contenido</p><img src=\"https://example.com/pixel.png\">";
        var first = Mail("Ana Pérez", "ana@aurora.test", "Presupuesto de la obra", "<p>Hola, ¿me envías el presupuesto?</p>", b => { b.Attachments.Add("plano.txt", Encoding.UTF8.GetBytes("plano")); b.Attachments.Add("nota.pdf", new byte[5000]); });
        await Deliver(first, Mail("Malo", "malo@evil.example", "Correo con scripts", evil));
        var acc = new Account { DisplayName = "Demo", Email = "demo@aurora.test", UserName = "demo@aurora.test", ImapHost = "127.0.0.1", ImapPort = 3143, ImapSecurity = SecurityMode.None, SmtpHost = "127.0.0.1", SmtpPort = 3025, SmtpSecurity = SecurityMode.None };
        using (var db = new MailDbContext()) { db.Accounts.Add(acc); await db.SaveChangesAsync(); }
        CredentialService.Save(acc.Id, "password", "demo123");
        MailService.Start(acc);
        Check("Sincroniza Recibidos", await Until(() => Task.FromResult(Db(d => d.Messages.Count()) >= 2)));
        Check("DateTicks relleno", Db(d => d.Messages.All(m => m.DateTicks > 0)));
        Check("Carpetas detectadas", await Until(() => Task.FromResult(Db(d => d.Folders.Any(f => f.Kind == FolderKind.Drafts) && d.Folders.Any(f => f.Kind == FolderKind.Trash)))));

        // ---------- Reglas, pestañas y conversación ----------
        using (var db = new MailDbContext())
        {
            db.Rules.Add(new MailRule { Name = "Facturas", SubjectContains = "factura", Action = RuleAction.Move, Argument = "Facturas" });
            db.Rules.Add(new MailRule { Name = "Etiqueta", FromContains = "jefe@", Action = RuleAction.Tag, Argument = "Urgente" });
            await db.SaveChangesAsync();
        }
        var promo = Mail("Tienda", "ofertas@tienda.example", "50 % de descuento", "<p>Rebajas</p>"); promo.Headers.Add("List-Unsubscribe", "<https://tienda.example/baja>");
        await Deliver(Mail("Luz", "luz@luz.example", "Tu factura de diciembre", "<p>Factura</p>"), Mail("Jefe", "jefe@trabajo.example", "Llámame", "<p>Ya</p>"), promo,
            Mail("Red", "aviso@linkedin.com", "Nueva invitación", "<p>x</p>"), Mail("Ana Pérez", "ana@aurora.test", "RE: Presupuesto de la obra", "<p>Gracias</p>", null, first.MessageId));
        Check("Regla: mover", await Until(() => Task.FromResult(Db(d => d.Folders.Any(f => f.DisplayName == "Facturas" && d.Messages.Any(m => m.FolderId == f.Id)) || !d.Messages.Any(m => m.Subject.Contains("factura")) && d.Messages.Any(m => m.Subject == "Llámame")))));
        Check("Regla: en el servidor", await Until(async () => (await InboxOf("demo@aurora.test", "demo123", "Facturas")).Count == 1));
        Check("Regla: etiqueta", await Until(() => Task.FromResult(Db(d => d.Metas.Any(m => m.Tag == "Urgente")))));
        Check("Pestañas", await Until(() => Task.FromResult(Db(d => d.Messages.Any(m => m.Subject.StartsWith("50") && m.Category == 2) && d.Messages.Any(m => m.FromAddress.EndsWith("linkedin.com") && m.Category == 1) && d.Messages.Any(m => m.Subject == "Llámame" && m.Category == 0)))));
        Check("Conversación comparte hilo", Db(d => d.Messages.Where(m => m.Subject.Contains("Presupuesto")).Select(m => m.ThreadKey).Distinct().Count()) == 1);

        // ---------- Adjuntos ----------
        var withAtt = Db(d => d.Messages.AsNoTracking().First(m => m.Subject == "Presupuesto de la obra"));
        var full = (await MailService.LoadBodyAsync(withAtt))!;
        var infos = System.Text.Json.JsonSerializer.Deserialize<List<AttachmentInfo>>(full.AttachmentsJson!)!;
        Directory.CreateDirectory(AppPaths.TempDir);
        var file = Path.Combine(AppPaths.TempDir, "plano.txt");
        await MailService.SaveAttachmentAsync(full, infos.First(i => i.FileName == "plano.txt"), file);
        Check("Adjunto con marca de internet", File.ReadAllText(file) == "plano" && File.ReadAllText(file + ":Zone.Identifier").Contains("ZoneId=3"));

        // ---------- Bandeja de salida ----------
        Draft NewDraft(string s) => new() { AccountId = acc.Id, To = "ana@aurora.test", Subject = s, Html = "<p>hola</p>", Text = "hola" };
        var d1 = NewDraft("Envío con adjunto"); d1.Attachments.Add(file); d1.RemindDays = 1;
        var item = OutboxService.Queue(d1, undo: false);
        File.Delete(file); // el original desaparece: debe salir igual
        Check("Envía con copia del adjunto", await Until(async () => (await InboxOf("ana@aurora.test", "ana123")).Any(m => m.Subject == "Envío con adjunto" && m.Attachments.Count() == 1 && m.MessageId == item.MessageId)));
        Check("Copia en Enviados", await Until(async () => (await InboxOf("demo@aurora.test", "demo123", "Sent")).Any(m => m.Subject == "Envío con adjunto")));
        Check("Bandeja vacía y sin archivos", await Until(() => Task.FromResult(OutboxService.Snapshot().Count == 0 && !Directory.Exists(OutboxStore.FilesDir(item.Id)))));
        Check("Recordatorio creado", await Until(() => Task.FromResult(Db(d => d.FollowUps.Any()))));

        SettingsService.Current.UndoSendSeconds = 30;
        var undo = OutboxService.Queue(NewDraft("Deshacer"));
        Check("Deshacer devuelve el borrador", OutboxService.TakeBack(undo.Id)?.Subject == "Deshacer" && OutboxService.Snapshot().Count == 0);

        var due = DateTime.UtcNow.AddSeconds(4);
        OutboxService.Queue(NewDraft("Programado"), sendAtUtc: due);
        await Task.Delay(1500);
        bool early = (await InboxOf("ana@aurora.test", "ana123")).Any(m => m.Subject == "Programado");
        Check("Envío programado a su hora", !early && await Until(async () => (await InboxOf("ana@aurora.test", "ana123")).Any(m => m.Subject == "Programado")));

        using (var db = new MailDbContext()) await db.Accounts.ExecuteUpdateAsync(x => x.SetProperty(a => a.SmtpPort, 3999)); // servidor «caído»
        var off = OutboxService.Queue(NewDraft("Sin conexión"), undo: false);
        Check("Sin servidor: espera y no se pierde", await Until(() => Task.FromResult(OutboxService.Snapshot().Any(i => i.Id == off.Id && i.State == OutboxState.Waiting && i.Attempts == 1)))
            && OutboxStore.Load().Any(i => i.Id == off.Id), OutboxService.Snapshot().FirstOrDefault()?.LastError);
        using (var db = new MailDbContext()) await db.Accounts.ExecuteUpdateAsync(x => x.SetProperty(a => a.SmtpPort, 3025));
        MailService.WakeAll();
        Check("Vuelve la conexión: sale una sola vez", await Until(async () => (await InboxOf("ana@aurora.test", "ana123")).Any(m => m.Subject == "Sin conexión")) && (await InboxOf("ana@aurora.test", "ana123")).Count(m => m.Subject == "Sin conexión") == 1);

        // ---------- Borradores ----------
        var dr = NewDraft("Borrador"); dr.Bcc = "oculto@aurora.test";
        await OutboxService.SaveDraftAsync(dr);
        Check("Borrador en el servidor", (await InboxOf("demo@aurora.test", "demo123", "Drafts")).Any(m => m.Subject == "Borrador"));
        var draftFolder = Db(d => d.Folders.AsNoTracking().First(f => f.Kind == FolderKind.Drafts));
        await MailService.SyncFolderAsync(acc.Id, draftFolder.Id);
        var saved = Db(d => d.Messages.AsNoTracking().First(m => m.Subject == "Borrador"));
        Check("CCO recuperado al editar", (await MailService.DraftHeadersAsync(saved)).Bcc.Contains("oculto@aurora.test"));
        bool threw = false; try { await MailService.AppendAsync(new Account { Id = 99 }, FolderKind.Drafts, new MimeMessage(), MessageFlags.Draft); } catch { threw = true; }
        Check("Guardar sin conexión avisa", threw);
        var ra = ReplyBuilder.Create(new MailMessage { AccountId = acc.Id, FromAddress = "a@x.com", To = "\"Pérez, Ana\" <ana@x.com>, demo@aurora.test", Cc = "b@x.com" }, ReplyBuilder.Mode.ReplyAll, acc);
        Check("Responder a todos con coma en el nombre", OutboxService.ParseRecipients(ra.Cc) is { Bad.Count: 0, Ok.Count: 2 } p && p.Ok.All(x => x.Address != "demo@aurora.test"), ra.Cc);

        // ---------- Posponer, búsqueda en servidor ----------
        var jefe = Db(d => d.Messages.AsNoTracking().First(m => m.Subject == "Llámame"));
        await MetaService.SnoozeAsync(new[] { jefe }, DateTime.UtcNow.AddHours(1));
        Check("Pospuesto guardado con su etiqueta", Db(d => d.Metas.Any(m => m.SnoozedUntilUtc != null && m.Tag == "Urgente")));
        using (var db = new MailDbContext()) await db.Metas.ExecuteUpdateAsync(x => x.SetProperty(m => m.SnoozedUntilUtc, DateTime.UtcNow.AddSeconds(-5)));
        await MetaService.TickAsync();
        Check("Vuelve al vencer", Db(d => !d.Metas.Any(m => m.SnoozedUntilUtc != null) && d.Metas.Any(m => m.Tag == "Urgente")));
        using (var db = new MailDbContext()) await db.Messages.Where(m => m.Subject == "Presupuesto de la obra").ExecuteDeleteAsync();
        var (added, errs) = await MailService.SearchServerAsync("subject:Presupuesto", CancellationToken.None);
        Check("Búsqueda en el servidor", added >= 1 && errs.Count == 0 && Db(d => d.Messages.Any(m => m.Sparse && m.Subject == "Presupuesto de la obra")), $"{added} {string.Join(";", errs)}");

        // ---------- Copia de seguridad ----------
        var zip = Path.Combine(AppPaths.TempDir, "copia.zip");
        await BackupService.CreateAsync(zip);
        using (var z = System.IO.Compression.ZipFile.OpenRead(zip))
            Check("Copia creada", z.GetEntry("aurora.db")!.Length > 0 && z.GetEntry("settings.json") != null && !new StreamReader(z.GetEntry("settings.json")!.Open()).ReadToEnd().Contains("demo123"));

        // ---------- VPN: túnel WireGuard real entre dos procesos ----------
        await VpnTest(acc);
    }

    private static (string Priv, string Pub) Keys()
    {
        var k = new Org.BouncyCastle.Crypto.Parameters.X25519PrivateKeyParameters(new Org.BouncyCastle.Security.SecureRandom());
        return (Convert.ToBase64String(k.GetEncoded()), Convert.ToBase64String(k.GeneratePublicKey().GetEncoded()));
    }

    private static async Task VpnTest(Account acc)
    {
        using var web = new HttpListener();
        web.Prefixes.Add("http://127.0.0.1:18080/");
        web.Start();
        _ = Task.Run(async () => { while (web.IsListening) { var c = await web.GetContextAsync(); var b = Encoding.UTF8.GetBytes("ip=203.0.113.7\nloc=DO\n"); c.Response.OutputStream.Write(b); c.Response.Close(); } });
        var (sPriv, sPub) = Keys(); var (cPriv, cPub) = Keys();
        var conf = Path.Combine(AppPaths.TempDir, "servidor.conf");
        File.WriteAllText(conf, $"[Interface]\nPrivateKey = {sPriv}\nAddress = 10.9.0.1/32\nListenPort = 51899\n\n[Peer]\nPublicKey = {cPub}\nAllowedIPs = 10.9.0.2/32\n\n" +
            "[TCPServerTunnel]\nListenPort = 8080\nTarget = 127.0.0.1:18080\n\n[TCPServerTunnel]\nListenPort = 3143\nTarget = 127.0.0.1:3143\n\n[TCPServerTunnel]\nListenPort = 3025\nTarget = 127.0.0.1:3025\n");
        using var server = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "vpn", "wireproxy.exe"), new[] { "-s", "-c", conf }) { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            VpnService.ProbeUrl = "http://10.9.0.1:8080/";
            var p = VpnService.Import("casa-RD.conf", $"[Interface]\nPrivateKey = {cPriv}\nAddress = 10.9.0.2/32\n[Peer]\nPublicKey = {sPub}\nAllowedIPs = 0.0.0.0/0\nEndpoint = 127.0.0.1:51899\n");
            Check("VPN: importa RD", p.Country == "DO");
            await VpnService.TurnOnAsync(p);
            Check("VPN: conecta por el túnel", VpnService.State == VpnState.On && VpnService.ExitCountry == "DO", VpnService.Status);
            Check("VPN: la clave no queda en disco", Directory.GetFiles(AppPaths.TempDir, "vpn-*.conf").Length == 0);
            // 10.9.0.1 solo existe dentro del túnel: si el correo llega, ha pasado por la VPN.
            using (var db = new MailDbContext()) await db.Accounts.ExecuteUpdateAsync(x => x.SetProperty(a => a.ImapHost, "10.9.0.1").SetProperty(a => a.SmtpHost, "10.9.0.1"));
            await MailService.RestartAllAsync();
            await Deliver(Mail("Por VPN", "vpn@aurora.test", "Recibido por la VPN", "<p>x</p>"));
            Check("VPN: recibe correo por el túnel", await Until(() => Task.FromResult(Db(d => d.Messages.Any(m => m.Subject == "Recibido por la VPN")))), MailService.LastError(acc.Id));
            OutboxService.Queue(new Draft { AccountId = acc.Id, To = "ana@aurora.test", Subject = "Enviado por la VPN", Html = "<p>x</p>", Text = "x" }, undo: false);
            Check("VPN: envía por el túnel", await Until(async () => (await InboxOf("ana@aurora.test", "ana123")).Any(m => m.Subject == "Enviado por la VPN")));

            // Caída: el correo es alcanzable directamente (127.0.0.1), pero no debe usarse esa vía.
            using (var db = new MailDbContext()) await db.Accounts.ExecuteUpdateAsync(x => x.SetProperty(a => a.ImapHost, "127.0.0.1").SetProperty(a => a.SmtpHost, "127.0.0.1"));
            server.Kill();
            await VpnService.TurnOnAsync(p);
            Check("VPN: caída detectada", VpnService.State == VpnState.Down, VpnService.Status);
            bool blocked = false; try { VpnService.MailProxy(); } catch (VpnDownException) { blocked = true; }
            var stuck = OutboxService.Queue(new Draft { AccountId = acc.Id, To = "ana@aurora.test", Subject = "No debe salir", Html = "<p>x</p>", Text = "x" }, undo: false);
            await Task.Delay(4000);
            Check("VPN: caída, nada sale sin ella", blocked && !(await InboxOf("ana@aurora.test", "ana123")).Any(m => m.Subject == "No debe salir") && OutboxService.Snapshot().Any(i => i.Id == stuck.Id && i.State == OutboxState.Waiting), OutboxService.Snapshot().FirstOrDefault()?.LastError);
            bool http = false; try { using var h = VpnService.CreateHttp(TimeSpan.FromSeconds(5)); await h.GetStringAsync("http://192.0.2.1/"); } catch { http = true; }
            Check("VPN: caída, HTTP bloqueado", http);
            await VpnService.TurnOffAsync();
            MailService.WakeAll();
            Check("VPN apagada: vuelve la conexión normal y sale lo pendiente", await Until(async () => (await InboxOf("ana@aurora.test", "ana123")).Any(m => m.Subject == "No debe salir")));
            await VpnService.RemoveAsync(p);
            Check("VPN: clave eliminada al quitar", CredentialService.Get(0, "vpn-" + p.Id) == null);
        }
        finally { try { server.Kill(); } catch { } web.Stop(); File.Delete(conf); }
    }
}
#endif
