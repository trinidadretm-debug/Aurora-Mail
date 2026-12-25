using AuroraMail.Helpers;
using AuroraMail.Models;

namespace AuroraMail.Services;

public record ProviderPreset(string Id, string Name, string Color,
    string ImapHost, int ImapPort, SecurityMode ImapSec,
    string SmtpHost, int SmtpPort, SecurityMode SmtpSec, AuthKind OAuth, string Hint);

/// <summary>Servidores conocidos + autodetección por dominio.</summary>
public static class ProviderPresets
{
    public static readonly ProviderPreset Gmail = new("gmail", "Gmail", "#EA4335",
        "imap.gmail.com", 993, SecurityMode.SslTls, "smtp.gmail.com", 587, SecurityMode.StartTls, AuthKind.OAuthGoogle,
        L.T("Inicia sesión con Google o usa una contraseña de aplicación (myaccount.google.com › Seguridad)."));
    public static readonly ProviderPreset Outlook = new("outlook", "Outlook / Hotmail / 365", "#0F6CBD",
        "outlook.office365.com", 993, SecurityMode.SslTls, "smtp-mail.outlook.com", 587, SecurityMode.StartTls, AuthKind.OAuthMicrosoft,
        L.T("Microsoft exige OAuth 2.0: configura el Client ID de Azure en Configuración › Cuentas."));
    public static readonly ProviderPreset Yahoo = new("yahoo", "Yahoo", "#6001D2",
        "imap.mail.yahoo.com", 993, SecurityMode.SslTls, "smtp.mail.yahoo.com", 465, SecurityMode.SslTls, AuthKind.Password,
        L.T("Yahoo requiere una contraseña de aplicación (Seguridad de la cuenta › Generar contraseña de app)."));
    public static readonly ProviderPreset ICloud = new("icloud", "iCloud", "#3B82F6",
        "imap.mail.me.com", 993, SecurityMode.SslTls, "smtp.mail.me.com", 587, SecurityMode.StartTls, AuthKind.Password,
        L.T("Usa una contraseña específica de app generada en appleid.apple.com."));
    public static readonly ProviderPreset Claro = new("claro", "Claro", "#DA291C",
        "mail.claro.net.do", 993, SecurityMode.SslTls, "mail.claro.net.do", 465, SecurityMode.SslTls, AuthKind.Password,
        L.T("Escribe tu usuario y contraseña de Claro. Los servidores ya están puestos."));
    public static readonly ProviderPreset Exchange = new("exchange", "Exchange", "#0078D4",
        "", 993, SecurityMode.SslTls, "", 587, SecurityMode.StartTls, AuthKind.Password,
        L.T("Introduce los servidores IMAP/SMTP de tu organización. EWS llegará en una versión posterior."));
    public static readonly ProviderPreset Other = new("other", L.T("Otra cuenta"), "#8B9CFF",
        "", 993, SecurityMode.SslTls, "", 587, SecurityMode.StartTls, AuthKind.Password,
        L.T("Escribe tu correo y pulsa Autodetectar, o rellena los servidores a mano."));

    public static readonly ProviderPreset[] All = { Gmail, Outlook, Yahoo, ICloud, Claro, Exchange, Other };

    /// <summary>Servidor y puerto alternativos si los de Claro no responden (mail.claro.net.do no siempre existe en su DNS).</summary>
    public static readonly (string Imap, string Smtp, int SmtpPort, SecurityMode SmtpSec)[] ClaroAlternatives =
    {
        ("mail.claro.net.do", "mail.claro.net.do", 587, SecurityMode.StartTls),
        ("imap.claro.net.do", "smtp.claro.net.do", 465, SecurityMode.SslTls),
        ("imap.claro.net.do", "smtp.claro.net.do", 587, SecurityMode.StartTls),
    };

    private static readonly Dictionary<string, ProviderPreset> ByDomain = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gmail.com"] = Gmail, ["googlemail.com"] = Gmail,
        ["outlook.com"] = Outlook, ["hotmail.com"] = Outlook, ["live.com"] = Outlook, ["msn.com"] = Outlook,
        ["outlook.es"] = Outlook, ["hotmail.es"] = Outlook,
        ["yahoo.com"] = Yahoo, ["yahoo.es"] = Yahoo, ["ymail.com"] = Yahoo,
        ["icloud.com"] = ICloud, ["me.com"] = ICloud, ["mac.com"] = ICloud,
        ["claro.net.do"] = Claro,
    };

    public static ProviderPreset? FromEmail(string email)
    {
        var at = email.LastIndexOf('@');
        if (at < 0) return null;
        return ByDomain.TryGetValue(email[(at + 1)..].Trim(), out var p) ? p : null;
    }

    public static ProviderPreset ById(string id) => All.FirstOrDefault(p => p.Id == id) ?? Other;

    /// <summary>Prueba nombres de servidor habituales (imap.dominio, mail.dominio) en el puerto 993.</summary>
    public static async Task<(string imap, string smtp)?> GuessServersAsync(string email, CancellationToken ct)
    {
        var at = email.LastIndexOf('@');
        if (at < 0) return null;
        var domain = email[(at + 1)..].Trim();
        foreach (var prefix in new[] { "imap.", "mail.", "" })
        {
            var host = prefix + domain;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(4));
                if (VpnService.MailProxy() is { } proxy) { using var s = await proxy.ConnectAsync(host, 993, cts.Token); }
                else { using var tcp = new System.Net.Sockets.TcpClient(); await tcp.ConnectAsync(host, 993, cts.Token); }
                var smtp = prefix == "imap." ? "smtp." + domain : host;
                return (host, smtp);
            }
            catch { }
        }
        return null;
    }
}
