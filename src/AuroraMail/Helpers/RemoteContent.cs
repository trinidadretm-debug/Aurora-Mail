using System.Net.Http;
using AuroraMail.Services;
using Microsoft.Web.WebView2.Core;

namespace AuroraMail.Helpers;

/// <summary>Control de lo que un correo puede cargar de internet: bloqueado, normal o a través de la VPN.</summary>
public static class RemoteContent
{
    private static readonly HttpClient Http = VpnService.CreateHttp(TimeSpan.FromSeconds(20));

    public static void Attach(CoreWebView2 core, Func<bool> allowed)
    {
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += async (_, e) =>
        {
            var uri = e.Request.Uri;
            if (!uri.StartsWith("http:", StringComparison.OrdinalIgnoreCase) && !uri.StartsWith("https:", StringComparison.OrdinalIgnoreCase)) return;
            if (!allowed()) { e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Blocked", ""); return; }
            if (!VpnService.Enabled) return; // conexión normal
            // Con la VPN encendida WebView2 no debe salir por su cuenta: la imagen se pide por el túnel.
            var deferral = e.GetDeferral();
            try
            {
                using var resp = await Http.GetAsync(uri);
                var type = resp.Content.Headers.ContentType?.MediaType ?? "";
                bool ok = resp.IsSuccessStatusCode && (type.StartsWith("image/") || type.StartsWith("font/") || type == "text/css");
                var bytes = ok ? await resp.Content.ReadAsByteArrayAsync() : Array.Empty<byte>();
                e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(bytes).AsRandomAccessStream(),
                    ok ? 200 : 404, ok ? "OK" : "Not Found", "Content-Type: " + type);
            }
            catch { e.Response = core.Environment.CreateWebResourceResponse(null, 502, "VPN", ""); }
            finally { deferral.Complete(); }
        };
    }
}
