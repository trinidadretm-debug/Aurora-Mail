#if DEBUG
using System.Runtime.InteropServices;
using AuroraMail.Data;
using AuroraMail.Helpers;
using AuroraMail.Models;
using AuroraMail.Services;
using AuroraMail.ViewModels;
using AuroraMail.Views;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace AuroraMail;

/// <summary>Recorre las pantallas con datos ficticios y guarda capturas (pruebas y README). Solo desarrollo y perfil aislado.</summary>
internal static class UiTest
{
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out RECT r);
    private struct RECT { public int L, T, R, B; }
    private static string _dir = "";
    private static readonly List<string> Log = new();

    private static void Shot(Window w, string name)
    {
        var h = WindowNative.GetWindowHandle(w);
        GetClientRect(h, out var r);
        using var bmp = new System.Drawing.Bitmap(r.R, r.B);
        using (var g = System.Drawing.Graphics.FromImage(bmp)) { var dc = g.GetHdc(); PrintWindow(h, dc, 3); g.ReleaseHdc(dc); }
        bmp.Save(Path.Combine(_dir, $"{name}.png"));
    }
    private static async Task<string> ReaderText(MainWindow m) => await m.TestBody();
    private static void Check(string name, bool ok, string d = "") => Log.Add($"{(ok ? "OK  " : "FALLO")} {name} {d}");

    public static async Task RunAsync()
    {
        if (AppPaths.Profile == null) return;
        _dir = Environment.GetEnvironmentVariable("AURORA_SHOTS") ?? AppPaths.TempDir;
        Directory.CreateDirectory(_dir);
        try { await Core(); } catch (Exception ex) { Log.Add("FALLO excepción " + ex); }
        File.WriteAllLines(Path.Combine(_dir, "uitest.txt"), Log);
        Environment.Exit(Log.Count(l => l.StartsWith("FALLO")));
    }

    private static async Task Core()
    {
        var m = App.Main!; var vm = m.VM; var s = SettingsService.Current;
        m.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(40, 40, 1500, 900));
        await Task.Delay(1500);
        using (var db = new MailDbContext())
            if (!db.Accounts.Any())
            {
                foreach (var (mail, pass, name, alias, color) in new[] { ("demo@aurora.test", "demo123", "Laura Gómez", L.English ? "Work" : "Trabajo", "#8B9CFF"), ("ana@aurora.test", "ana123", "Laura Gómez", "Personal", "#81C995") })
                {
                    var a = new Account { DisplayName = name, Email = mail, UserName = mail, Alias = alias, ColorHex = color, ImapHost = "127.0.0.1", ImapPort = 3143, ImapSecurity = SecurityMode.None, SmtpHost = "127.0.0.1", SmtpPort = 3025, SmtpSecurity = SecurityMode.None };
                    db.Accounts.Add(a); db.SaveChanges();
                    CredentialService.Save(a.Id, "password", pass);
                    MailService.Start(a);
                }
            }
        for (int i = 0; i < 60; i++) { await Task.Delay(250); using var db = new MailDbContext(); if (db.Messages.Count() >= int.Parse(Environment.GetEnvironmentVariable("AURORA_EXPECT") ?? "5")) break; }
        await Task.Delay(1500);
        // Abrir cada correo una vez rellena la vista previa (GreenMail no la ofrece)
        s.Conversations = false;
        await vm.ReloadNavAsync(); await vm.ReloadMessagesAsync(true);
        foreach (var x in vm.Messages.ToList()) { await vm.OpenAsync(x); await Task.Delay(150); }
        await vm.SetReadAsync(vm.Messages.Where(x => !x.Model.FromAddress.Contains("obras")).ToList(), false);
        await Task.Delay(1500);
        s.Conversations = true;
        await vm.ReloadNavAsync(); await vm.ReloadMessagesAsync(true);
        var tagged = vm.Messages.FirstOrDefault(x => x.Model.HasAttachments);
        if (tagged != null) await vm.SetTagAsync(new[] { tagged }, "Cliente");
        var bill = vm.Messages.FirstOrDefault(x => x.Model.FromAddress.Contains("luz")); if (bill != null) await vm.SetTagAsync(new[] { bill }, "Factura");
        ThemeService.SetTheme(ThemeMode.Dark);
        var conv = vm.Messages.FirstOrDefault(x => x.Thread.Count > 1);
        Check("Conversación agrupada", conv != null, conv?.Thread.Count.ToString() ?? "");
        if (conv != null) await vm.OpenAsync(conv);
        await Task.Delay(2500);
        Shot(m, "1-bandeja-oscuro");
        ThemeService.SetTheme(ThemeMode.Light);
        if (tagged != null) await vm.OpenAsync(vm.Messages.First(x => x.Id == tagged.Id || x.Thread.Any(t => t.Id == tagged.Id)));
        await Task.Delay(1800);
        Shot(m, "2-bandeja-claro");
        Check("Pestañas visibles", vm.ShowCategories && m.TestCategoryBarVisible);
        // Abrir correos muy seguidos: el cuerpo debe ser siempre el del último
        var rows = vm.Messages.Where(x => !x.Model.FromAddress.Contains("evil")).ToList();
        bool same = true; string seen = "";
        for (int k = 0; k < 8; k++)
        {
            var row = rows[k % rows.Count];
            await vm.OpenAsync(row);
            if (k % 2 == 0) await Task.Delay(700); else { await Task.Delay(30); continue; }
            var words = AiService.HtmlToText(vm.Current!.BodyHtml ?? "").Split(' ', '\n').Select(w => w.Trim('.', ',', '?', '¿')).Where(w => w.Length > 5).Take(3).ToList();
            var body = await ReaderText(m);
            if (!words.All(body.Contains)) { same = false; seen = row.Subject + " → " + body; }
        }
        Check("El visor muestra el correo elegido", same, seen);

        // Deshacer borrar
        int before = vm.Messages.Count; var victim = vm.Messages[^1];
        await vm.DeleteAsync(new[] { victim });
        Check("Borrar oculta la fila", vm.Messages.Count == before - 1);
        await Task.Delay(400);
        Shot(m, "deshacer");
        m.TestToastAction();
        await Task.Delay(1200);
        Check("Deshacer la devuelve", vm.Messages.Any(x => x.Id == victim.Id));

        // Correo malicioso: responder no puede ejecutar nada
        var evil = vm.Messages.FirstOrDefault(x => x.Model.FromAddress.Contains("evil"));
        if (evil != null)
        {
            await vm.OpenAsync(evil);
            await Task.Delay(1000);
            m.TestReply(evil);
            for (int i = 0; i < 60 && (ComposeWindow.OpenWindows.Count == 0 || !ComposeWindow.OpenWindows[0].TestReady); i++) await Task.Delay(250);
            await Task.Delay(2000);
            Check("Script del correo no envía ni cierra", ComposeWindow.OpenWindows.Count == 1 && OutboxService.Snapshot().Count == 0);
            var w = ComposeWindow.OpenWindows[0];
            Check("Script del correo no se ejecuta", await w.TestEval("window.hacked===undefined && document.title===''") == "true", await w.TestEval("String(window.hacked)+document.title"));
            Check("El editor funciona", (await w.TestEval("document.getElementById('ed').innerText")).Contains("Contenido") && await w.TestEval("typeof userNodes") == "\"function\"");
            Check("Imagen remota bloqueada", await w.TestEval("Array.from(document.images).every(i=>i.naturalWidth===0)") == "true");
            w.TestClose();
            await Task.Delay(500);
        }
        else Check("Hay correo malicioso", false);

        // Redactar
        m.OpenCompose(new Draft { AccountId = vm.Accounts.Keys.First(), To = "carlos@obras.example", Subject = L.English ? "Quote for the terrace" : "Presupuesto de la terraza",
            Html = L.English ? "<p>Hi Carlos,</p><p>Here's the updated quote. The work would start on <b>12 January</b> and take three weeks.</p><p>Let me know if that suits you.</p><p>Best,<br>Laura</p>" : "<p>Hola, Carlos:</p><p>Te envío el presupuesto actualizado. Las obras empezarían el <b>12 de enero</b> y durarían tres semanas.</p><p>Dime si te encaja.</p><p>Un saludo,<br>Laura</p>" });
        for (int i = 0; i < 60 && (ComposeWindow.OpenWindows.Count == 0 || !ComposeWindow.OpenWindows[0].TestReady); i++) await Task.Delay(250);
        await Task.Delay(1500);
        Shot(ComposeWindow.OpenWindows[0], "3-redactar");
        ComposeWindow.OpenWindows[0].TestClose();

        // Configuración
        using (var db = new MailDbContext())
            if (!db.Contacts.Any())
            {
                bool en = L.English; var t = DateTime.Today;
                db.Contacts.AddRange(new Contact { Name = "Carlos Rivas", Email = "carlos@obras.example", Phone = "600 000 001", Company = en ? "Rivas Builders" : "Obras Rivas" }, new Contact { Name = "Marta Soler", Email = "marta@estudio.example", Company = en ? "Soler Studio" : "Estudio Soler" });
                foreach (var (d, h, title) in new[] { (0, 10, en ? "Team meeting" : "Reunión de equipo"), (1, 16, en ? "Call with Carlos" : "Llamada con Carlos"), (4, 9, en ? "Site visit" : "Visita a la obra"), (-3, 12, en ? "Lunch with Marta" : "Comida con Marta"), (-8, 11, en ? "Dentist" : "Dentista") })
                    db.Events.Add(new CalendarEvent { Title = title, StartUtc = t.AddDays(d).AddHours(h).ToUniversalTime(), EndUtc = t.AddDays(d).AddHours(h + 1).ToUniversalTime(), ReminderMinutes = -1 });
                db.Rules.Add(new MailRule { Name = en ? "Invoices" : "Facturas", SubjectContains = en ? "invoice" : "factura", Action = RuleAction.Tag, Argument = "Factura" });
                db.SaveChanges();
            }
        ThemeService.SetTheme(ThemeMode.Dark);
        int n = 4;
        foreach (var sec in new[] { "calendar", "vpn", "general", "rules", "contacts", "backup", "accounts", "signatures", "ai", "notifications", "appearance", "privacy" })
        {
            m.OpenSettings(sec);
            await Task.Delay(1500);
            Shot(m, $"{n++}-{sec}");
            Check("Página dentro de la ventana: " + sec, m.TestSettingsFits());
        }
        // Claro: solo usuario y contraseña, y servidores alternativos (contra el servidor de correo local)
        m.OpenSettings("accounts"); await Task.Delay(800);
        var dlg = new AddAccountDialog { XamlRoot = m.Content.XamlRoot, RequestedTheme = Microsoft.UI.Xaml.ElementTheme.Dark };
        var shown = dlg.ShowAsync(); await Task.Delay(900); Shot(m, "claro-lista");
        dlg.StartWith(ProviderPresets.Claro); await Task.Delay(900); Shot(m, "claro-formulario");
        var (fields, built) = dlg.TestSimple("juan");
        Check("Claro: solo dos campos", fields == 2, fields.ToString());
        Check("Claro: datos puestos", built is { Email: "juan@claro.net.do", UserName: "juan@claro.net.do", ImapHost: "mail.claro.net.do", ImapPort: 993, ImapSecurity: SecurityMode.SslTls, SmtpHost: "mail.claro.net.do", SmtpPort: 465, SmtpSecurity: SecurityMode.SslTls, Provider: "claro" });
        dlg.StartWith(ProviderPresets.Yahoo); await Task.Delay(300);
        Check("Los demás proveedores siguen igual", dlg.TestSimple("juan").Fields > 2);
        dlg.Hide(); await shown;
        Account Local() => new() { Email = "demo@aurora.test", UserName = "demo@aurora.test", ImapHost = "no-existe.invalid", ImapPort = 3143, ImapSecurity = SecurityMode.None, SmtpHost = "no-existe.invalid", SmtpPort = 3025, SmtpSecurity = SecurityMode.None };
        var alt = new[] { ("tampoco.invalid", "tampoco.invalid", 3025, SecurityMode.None), ("127.0.0.1", "127.0.0.1", 3025, SecurityMode.None) };
        var x1 = Local(); var r1 = await MailConnection.TestWithAlternativesAsync(x1, "demo123", alt, TimeSpan.FromSeconds(8));
        Check("Alternativos: encuentra el que funciona", r1 == null && x1.ImapHost == "127.0.0.1", r1 ?? "");
        var x2 = Local(); x2.ImapHost = x2.SmtpHost = "127.0.0.1"; var r2 = await MailConnection.TestWithAlternativesAsync(x2, "mala", alt, TimeSpan.FromSeconds(8));
        Check("Alternativos: con clave mala no insiste", r2 != null && x2.ImapHost == "127.0.0.1", r2 ?? "");
        var x3 = Local(); var r3 = await MailConnection.TestWithAlternativesAsync(x3, "demo123", alt[..1], TimeSpan.FromSeconds(8));
        Check("Alternativos: si ninguno responde, avisa", r3 != null && x3.ImapHost == "no-existe.invalid", r3 ?? "");
        // Ventana de Proton: página local que descarga como la suya (sin cuenta real)
        Check("Solo páginas de Proton", ProtonWindow.IsProton("https://account.protonvpn.com/x") && ProtonWindow.IsProton("https://account.proton.me/") && !ProtonWindow.IsProton("https://protonvpn.com.evil.example/") && !ProtonWindow.IsProton("https://evilproton.me/") && !ProtonWindow.IsProton("http://proton.me/") && !ProtonWindow.IsProton("https://proton.me@evil.example/"));
        var page = Path.Combine(AppPaths.TempDir, "proton.html");
        Directory.CreateDirectory(AppPaths.TempDir);
        File.WriteAllText(page, "<script>function dl(n,t){var a=document.createElement('a');a.href=URL.createObjectURL(new Blob([t]));a.download=n;document.body.append(a);a.click()}</script><p>Proton</p>");
        ProtonWindow.TestUrl = new Uri(page).AbsoluteUri;
        ProtonWindow.Open();
        var pw = ProtonWindow.Current!;
        for (int i = 0; i < 40 && pw.TestCore?.Source != ProtonWindow.TestUrl; i++) await Task.Delay(250);
        await Task.Delay(800);
        await pw.TestCore!.ExecuteScriptAsync("dl('mipc.conf','[Interface]\\n# Key for mipc\\nPrivateKey = a\\nAddress = 10.2.0.2/32\\nDNS = 10.2.0.1\\n\\n[Peer]\\n# US-FREE#12\\nPublicKey = b\\nAllowedIPs = 0.0.0.0/0\\nEndpoint = 1.2.3.4:51820\\n')");
        for (int i = 0; i < 40 && s.VpnProfiles.Count == 0; i++) await Task.Delay(250);
        await Task.Delay(500);
        Check("Proton: el país se añade solo", s.VpnProfiles.Count == 1 && s.VpnProfiles[0].Country == "US" && !VpnService.Enabled, string.Join(",", s.VpnProfiles.Select(x => x.Country + " " + x.Name)));
        Check("Proton: la clave no queda en disco", Directory.GetFiles(AppPaths.TempDir, "proton-*.conf").Length == 0);
        Shot(pw, "proton-listo");
        await pw.TestCore.ExecuteScriptAsync("dl('ProtonVPN.exe','x')");
        await Task.Delay(1200);
        await pw.TestCore.ExecuteScriptAsync("location.href='https://example.com/'");
        await Task.Delay(1500);
        Check("Proton: ni programas ni otras webs", s.VpnProfiles.Count == 1 && pw.TestCore.Source == ProtonWindow.TestUrl, pw.TestCore.Source);
        ProtonWindow.TestUrl = null;
        pw.TestCore.Navigate("https://account.protonvpn.com/downloads");
        await Task.Delay(9000);
        Check("Proton: carga su web real", ProtonWindow.IsProton(pw.TestCore.Source), pw.TestCore.Source);
        Shot(pw, "proton-web");
        pw.Close();
        m.OpenSettings("vpn"); await Task.Delay(1200); Shot(m, "vpn-con-pais");
        await VpnService.RemoveAsync(s.VpnProfiles[0]);
        m.CloseSettings();
        await vm.SetReadAsync(vm.Messages.Take(1).ToList(), true);
    }
}
#endif
