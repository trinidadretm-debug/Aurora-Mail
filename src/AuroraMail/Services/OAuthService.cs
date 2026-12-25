using AuroraMail.Helpers;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AuroraMail.Models;

namespace AuroraMail.Services;

public record OAuthResult(string Email, string Name, string AccessToken, string RefreshToken, DateTime ExpiresUtc);

/// <summary>
/// OAuth 2.0 con el navegador del sistema (flujo "authorization code" + PKCE y redirección loopback).
/// Sirve para Gmail (IMAP/SMTP con XOAUTH2) y Outlook/Microsoft 365.
/// </summary>
public static class OAuthService
{
    private static readonly HttpClient Http = VpnService.CreateHttp(TimeSpan.FromSeconds(60));
    private static readonly Dictionary<int, (string token, DateTime expires)> AccessCache = new();

    private record Endpoints(string Auth, string Token, string Scopes);

    private static Endpoints For(AuthKind kind) => kind switch
    {
        AuthKind.OAuthGoogle => new("https://accounts.google.com/o/oauth2/v2/auth",
            "https://oauth2.googleapis.com/token", "https://mail.google.com/ openid email profile"),
        AuthKind.OAuthMicrosoft => new("https://login.microsoftonline.com/common/oauth2/v2.0/authorize",
            "https://login.microsoftonline.com/common/oauth2/v2.0/token",
            "https://outlook.office.com/IMAP.AccessAsUser.All https://outlook.office.com/SMTP.Send offline_access openid email profile"),
        _ => throw new ArgumentException(L.T("No es una cuenta OAuth"))
    };

    public static bool IsConfigured(AuthKind kind) => kind switch
    {
        AuthKind.OAuthGoogle => !string.IsNullOrWhiteSpace(SettingsService.Current.GoogleClientId),
        AuthKind.OAuthMicrosoft => !string.IsNullOrWhiteSpace(SettingsService.Current.MicrosoftClientId),
        _ => false
    };

    private static (string id, string? secret) Client(AuthKind kind) => kind == AuthKind.OAuthGoogle
        ? (SettingsService.Current.GoogleClientId.Trim(), NullIfEmpty(SettingsService.Current.GoogleClientSecret))
        : (SettingsService.Current.MicrosoftClientId.Trim(), null);

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Abre el navegador, espera la redirección en 127.0.0.1 y canjea el código por tokens.</summary>
    public static async Task<OAuthResult> SignInAsync(AuthKind kind, string? loginHint, CancellationToken ct)
    {
        var ep = For(kind);
        var (clientId, secret) = Client(kind);
        if (string.IsNullOrEmpty(clientId))
            throw new InvalidOperationException(L.T("Falta el Client ID de OAuth. Configúralo en Configuración › Cuentas."));

        int port = GetFreePort();
        // Microsoft acepta "http://localhost:puerto"; Google acepta "http://127.0.0.1:puerto".
        string host = kind == AuthKind.OAuthMicrosoft ? "localhost" : "127.0.0.1";
        string redirect = $"http://{host}:{port}/";
        string verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        string state = Base64Url(RandomNumberGenerator.GetBytes(16));

        var url = $"{ep.Auth}?client_id={Uri.EscapeDataString(clientId)}&response_type=code" +
                  $"&redirect_uri={Uri.EscapeDataString(redirect)}&scope={Uri.EscapeDataString(ep.Scopes)}" +
                  $"&code_challenge={challenge}&code_challenge_method=S256&state={state}" +
                  (kind == AuthKind.OAuthGoogle ? "&access_type=offline&prompt=consent" : "&prompt=select_account") +
                  (string.IsNullOrWhiteSpace(loginHint) ? "" : $"&login_hint={Uri.EscapeDataString(loginHint)}");

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirect);
        listener.Start();
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

        var ctxTask = listener.GetContextAsync();
        var done = await Task.WhenAny(ctxTask, Task.Delay(TimeSpan.FromMinutes(5), ct));
        if (done != ctxTask) throw new OperationCanceledException(L.T("Se agotó el tiempo de inicio de sesión."));
        var ctx = await ctxTask;
        var q = System.Web.HttpUtility.ParseQueryString(ctx.Request.Url?.Query ?? "");
        string html = "<html><head><meta charset='utf-8'><title>Aurora Mail</title></head><body style='font-family:Segoe UI;background:#0F1115;color:#E8EAF0;display:grid;place-items:center;height:100vh'>" +
                      L.T("<div><h2>Listo. Ya puedes volver a Aurora Mail.</h2></div></body></html>");
        var bytes = Encoding.UTF8.GetBytes(html);
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.OutputStream.WriteAsync(bytes, ct);
        ctx.Response.Close();

        if (q["state"] != state) throw new InvalidOperationException(L.T("Respuesta OAuth no válida (state)."));
        if (q["error"] is { } err) throw new InvalidOperationException(L.F($"Inicio de sesión cancelado: {err}"));
        var code = q["code"] ?? throw new InvalidOperationException(L.T("No se recibió el código de autorización."));

        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId, ["code"] = code, ["code_verifier"] = verifier,
            ["grant_type"] = "authorization_code", ["redirect_uri"] = redirect, ["scope"] = ep.Scopes
        };
        if (secret != null) form["client_secret"] = secret;
        using var doc = await PostAsync(ep.Token, form, ct);
        var root = doc.RootElement;
        var access = root.GetProperty("access_token").GetString()!;
        var refresh = root.TryGetProperty("refresh_token", out var r) ? r.GetString() ?? "" : "";
        var expires = DateTime.UtcNow.AddSeconds(root.TryGetProperty("expires_in", out var e) ? e.GetInt32() - 60 : 3000);
        string email = loginHint ?? "", name = "";
        if (root.TryGetProperty("id_token", out var idt) && idt.GetString() is { } jwt)
        {
            var payload = jwt.Split('.')[1];
            using var claims = JsonDocument.Parse(Base64UrlDecode(payload));
            var c = claims.RootElement;
            if (c.TryGetProperty("email", out var em)) email = em.GetString() ?? email;
            else if (c.TryGetProperty("preferred_username", out var pu)) email = pu.GetString() ?? email;
            if (c.TryGetProperty("name", out var nm)) name = nm.GetString() ?? "";
        }
        return new OAuthResult(email, name, access, refresh, expires);
    }

    /// <summary>Devuelve un access token válido, renovándolo con el refresh token si caducó.</summary>
    public static async Task<string> GetAccessTokenAsync(Account account, CancellationToken ct)
    {
        lock (AccessCache)
            if (AccessCache.TryGetValue(account.Id, out var c) && c.expires > DateTime.UtcNow) return c.token;

        var refresh = CredentialService.Get(account.Id, "refresh")
            ?? throw new InvalidOperationException(L.T("La sesión caducó. Vuelve a iniciar sesión en la cuenta."));
        var ep = For(account.Auth);
        var (clientId, secret) = Client(account.Auth);
        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId, ["refresh_token"] = refresh, ["grant_type"] = "refresh_token", ["scope"] = ep.Scopes
        };
        if (secret != null) form["client_secret"] = secret;
        using var doc = await PostAsync(ep.Token, form, ct);
        var root = doc.RootElement;
        var token = root.GetProperty("access_token").GetString()!;
        var expires = DateTime.UtcNow.AddSeconds(root.TryGetProperty("expires_in", out var e) ? e.GetInt32() - 60 : 3000);
        if (root.TryGetProperty("refresh_token", out var nr) && nr.GetString() is { Length: > 0 } newRefresh)
            CredentialService.Save(account.Id, "refresh", newRefresh);
        lock (AccessCache) AccessCache[account.Id] = (token, expires);
        return token;
    }

    public static void CacheToken(int accountId, string token, DateTime expires)
    {
        lock (AccessCache) AccessCache[accountId] = (token, expires);
    }

    private static async Task<JsonDocument> PostAsync(string url, Dictionary<string, string> form, CancellationToken ct)
    {
        using var resp = await Http.PostAsync(url, new FormUrlEncodedContent(form), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(L.F($"Error del servidor OAuth ({(int)resp.StatusCode}): {body}"));
        return JsonDocument.Parse(body);
    }

    private static int GetFreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
