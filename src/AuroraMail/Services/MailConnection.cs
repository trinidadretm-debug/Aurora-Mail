using AuroraMail.Helpers;
using AuroraMail.Models;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace AuroraMail.Services;

/// <summary>Crea y autentica conexiones IMAP/SMTP para una cuenta (contraseña o XOAUTH2).</summary>
public static class MailConnection
{
    public static SecureSocketOptions ToSocket(SecurityMode m) => m switch
    {
        SecurityMode.SslTls => SecureSocketOptions.SslOnConnect,
        SecurityMode.StartTls => SecureSocketOptions.StartTls,
        SecurityMode.None => SecureSocketOptions.None,
        _ => SecureSocketOptions.Auto
    };

    public static async Task<ImapClient> ConnectImapAsync(Account a, CancellationToken ct, string? passwordOverride = null)
    {
        var client = new ImapClient { Timeout = 60_000, ProxyClient = VpnService.MailProxy() };
        try
        {
            await client.ConnectAsync(a.ImapHost, a.ImapPort, ToSocket(a.ImapSecurity), ct);
            var user = string.IsNullOrWhiteSpace(a.UserName) ? a.Email : a.UserName;
            if (a.Auth == AuthKind.Password)
            {
                var pwd = passwordOverride ?? CredentialService.Get(a.Id, "password")
                          ?? throw new AuthenticationException(L.T("No hay contraseña guardada para esta cuenta."));
                await client.AuthenticateAsync(user, pwd, ct);
            }
            else
            {
                var token = await OAuthService.GetAccessTokenAsync(a, ct);
                await client.AuthenticateAsync(new SaslMechanismOAuth2(user, token), ct);
            }
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public static async Task<SmtpClient> ConnectSmtpAsync(Account a, CancellationToken ct, string? passwordOverride = null)
    {
        var client = new SmtpClient { Timeout = 60_000, ProxyClient = VpnService.MailProxy() };
        try
        {
            await client.ConnectAsync(a.SmtpHost, a.SmtpPort, ToSocket(a.SmtpSecurity), ct);
            var user = !string.IsNullOrWhiteSpace(a.SmtpUserName) ? a.SmtpUserName
                     : !string.IsNullOrWhiteSpace(a.UserName) ? a.UserName : a.Email;
            if (a.Auth == AuthKind.Password)
            {
                var pwd = passwordOverride ?? CredentialService.Get(a.Id, "smtp-password")
                          ?? CredentialService.Get(a.Id, "password")
                          ?? throw new AuthenticationException(L.T("No hay contraseña guardada para esta cuenta."));
                await client.AuthenticateAsync(user, pwd, ct);
            }
            else
            {
                var token = await OAuthService.GetAccessTokenAsync(a, ct);
                await client.AuthenticateAsync(new SaslMechanismOAuth2(user, token), ct);
            }
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Botón "Probar conexión": comprueba IMAP y SMTP con los datos del formulario.</summary>
    public static async Task<string?> TestAsync(Account a, string? password, CancellationToken ct)
    {
        try
        {
            using (var imap = await ConnectImapAsync(a, ct, password)) await imap.DisconnectAsync(true, ct);
        }
        catch (Exception ex) { return "IMAP: " + Friendly(ex); }
        try
        {
            using (var smtp = await ConnectSmtpAsync(a, ct, password)) await smtp.DisconnectAsync(true, ct);
        }
        catch (Exception ex) { return "SMTP: " + Friendly(ex); }
        return null;
    }

    public static string Friendly(Exception ex) => ex switch
    {
        AuthenticationException when ex.Message.Contains("Application-specific password", StringComparison.OrdinalIgnoreCase)
            => L.T("Gmail exige una contraseña de aplicación (myaccount.google.com/apppasswords) o iniciar sesión con Google"),
        AuthenticationException when ex.Message.Contains("basic", StringComparison.OrdinalIgnoreCase)
            => L.T("el proveedor ha desactivado el acceso con contraseña: usa OAuth (Iniciar sesión con Microsoft/Google)"),
        AuthenticationException => L.F($"usuario o contraseña incorrectos (¿necesitas una contraseña de aplicación?) [{ex.Message}]"),
        SslHandshakeException => L.T("fallo de seguridad SSL/TLS; revisa el puerto y el tipo de seguridad"),
        System.Net.Sockets.SocketException => L.T("no se pudo conectar con el servidor"),
        MailKit.Net.Proxy.ProxyProtocolException => L.T("la VPN no pudo llegar al servidor"),
        OperationCanceledException => L.T("tiempo de espera agotado"),
        _ => ex.Message
    };
}
