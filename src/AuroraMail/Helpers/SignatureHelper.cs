using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net;
using AuroraMail.Data;
using AuroraMail.Models;

namespace AuroraMail.Helpers;

/// <summary>
/// Firma de cada cuenta: texto + logo opcional.
/// El logo se guarda ya redimensionado y se inserta como data: URI; al enviar, OutboxService
/// lo convierte en imagen incrustada (cid:), así se ve sin «Mostrar imágenes» en el destinatario.
/// </summary>
public static class SignatureHelper
{
    /// <summary>Tamaños de logo en la firma (ancho en px). "Normal" es el habitual en firmas de correo.</summary>
    public static readonly (string Label, int Width)[] Sizes = { (L.T("Pequeño"), 120), ("Normal", 160), (L.T("Grande"), 220) };
    public const int MaxDisplayHeight = 80;
    private const int StoredMaxWidth = 480;   // 2× el tamaño grande: nítido en pantallas HiDPI
    private const int StoredMaxHeight = 240;
    public const long MaxSourceBytes = 10 * 1024 * 1024;

    private static string LogoDir => Path.Combine(AppPaths.DataDir, "logos");

    /// <summary>Copia la imagen elegida, redimensionada a tamaño de firma, y devuelve la ruta guardada.</summary>
    public static string SaveLogo(int accountId, string sourcePath)
    {
        if (new FileInfo(sourcePath).Length > MaxSourceBytes) throw new InvalidOperationException(L.T("La imagen supera 10 MB."));
        Directory.CreateDirectory(LogoDir);
        using var src = Image.FromFile(sourcePath);
        double scale = Math.Min(1.0, Math.Min((double)StoredMaxWidth / src.Width, (double)StoredMaxHeight / src.Height));
        int w = Math.Max(1, (int)Math.Round(src.Width * scale)), h = Math.Max(1, (int)Math.Round(src.Height * scale));
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(src, 0, 0, w, h);
        }
        // Nombre nuevo cada vez: evita que la vista previa muestre la versión en caché.
        foreach (var old in Directory.GetFiles(LogoDir, $"{accountId}_*.png")) { try { File.Delete(old); } catch { } }
        var path = Path.Combine(LogoDir, $"{accountId}_{DateTime.Now:yyyyMMddHHmmss}.png");
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    public static void DeleteLogo(string? path)
    {
        try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
    }

    public static bool HasLogo(Account a) => !string.IsNullOrEmpty(a.SignatureLogoPath) && File.Exists(a.SignatureLogoPath);
    public static bool HasSignature(Account a) => IsPro(a) || !string.IsNullOrWhiteSpace(a.Signature) || HasLogo(a);

    /// <summary>Ancho/alto en pantalla respetando el ancho elegido y el alto máximo de firma.</summary>
    public static (int Width, int Height) DisplaySize(string logoPath, int wantedWidth)
    {
        using var img = Image.FromFile(logoPath);
        double w = Math.Min(wantedWidth, img.Width);
        double h = w * img.Height / img.Width;
        if (h > MaxDisplayHeight) { h = MaxDisplayHeight; w = h * img.Width / img.Height; }
        return ((int)Math.Round(w), (int)Math.Round(h));
    }

    /// <summary>
    /// El TextBox de WinUI separa las líneas con "\r" (no "\n"): se normaliza para no perder los saltos de línea.
    /// </summary>
    public static string NormalizeLines(string? s) =>
        (s ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();

    public static bool IsPro(Account a) => a.SignatureStyle == "pro" && Template(a) != null;

    public static SignatureTemplate? Template(Account a)
    {
        if (string.IsNullOrWhiteSpace(a.SignatureTemplateJson)) return null;
        try { return System.Text.Json.JsonSerializer.Deserialize<SignatureTemplate>(a.SignatureTemplateJson); }
        catch { return null; }
    }

    private static string LogoImg(Account a, string extraStyle)
    {
        if (!HasLogo(a)) return "";
        var (w, h) = DisplaySize(a.SignatureLogoPath!, a.SignatureLogoWidth);
        var data = Convert.ToBase64String(File.ReadAllBytes(a.SignatureLogoPath!));
        return $"<img src=\"data:image/png;base64,{data}\" width=\"{w}\" height=\"{h}\" alt=\"{WebUtility.HtmlEncode(a.DisplayName)}\" " +
               $"style=\"display:block;border:0;{extraStyle}\">";
    }

    /// <summary>Firma en HTML según el estilo guardado en la cuenta (vista previa de Configuración).</summary>
    public static string Html(Account a) => Html(a, IsPro(a) ? "pro" : "simple");

    /// <summary>Firma en HTML del estilo pedido: "none", "simple" o "pro" (selector de Redactar).</summary>
    public static string Html(Account a, string style)
    {
        if (style == "pro")
        {
            var t = Template(a);
            return t == null ? "" : ProHtml(t, LogoImg(a, ""));
        }
        if (style != "simple" || !HasSimple(a)) return "";
        var sig = NormalizeLines(a.Signature);
        var text = sig.Length == 0 ? "" : "<br>" + WebUtility.HtmlEncode(sig).Replace("\n", "<br>");
        var logo = HasLogo(a) ? "<br>" + LogoImg(a, "margin-top:8px") : "";
        return $"<p class=\"aurora-signature\">--{text}{logo}</p>";
    }

    public static bool HasSimple(Account a) => !string.IsNullOrWhiteSpace(a.Signature) || HasLogo(a);
    public static bool HasPro(Account a) => Template(a) != null;

    /// <summary>Firma en texto plano (parte text/plain del correo; el logo no aplica).</summary>
    public static string Text(Account a)
    {
        if (IsPro(a))
        {
            var t = Template(a)!;
            var lines = new List<string>();
            var name = $"{t.NamePart1} {t.NamePart2}".Trim();
            if (name.Length > 0) lines.Add(name);
            if (!string.IsNullOrWhiteSpace(t.Subtitle)) lines.Add(t.Subtitle.Trim().ToUpperInvariant());
            foreach (var (_, label, value, _) in Rows(t)) lines.Add($"{label}: {value}");
            return lines.Count == 0 ? "" : "\n\n--\n" + string.Join("\n", lines);
        }
        var sig = NormalizeLines(a.Signature);
        return sig.Length == 0 ? "" : "\n\n--\n" + sig;
    }

    // ---------- Firma profesional ----------

    private static string SafeColor(string? hex, string fallback) =>
        hex != null && System.Text.RegularExpressions.Regex.IsMatch(hex.Trim(), "^#[0-9A-Fa-f]{6}$") ? hex.Trim() : fallback;

    private static string Digits(string s) => new(s.Where(char.IsDigit).ToArray());

    /// <summary>Filas de contacto: (icono, etiqueta, texto, enlace o null).</summary>
    private static IEnumerable<(string Icon, string Label, string Value, string? Href)> Rows(SignatureTemplate t)
    {
        if (!string.IsNullOrWhiteSpace(t.Phone)) yield return ("📞", L.T("Teléfono"), t.Phone.Trim(), "tel:" + Digits(t.Phone));
        if (!string.IsNullOrWhiteSpace(t.WhatsApp))
        {
            var d = Digits(t.WhatsApp);
            if (d.Length == 10) d = "1" + d; // números de 10 dígitos (RD, EE. UU.): prefijo +1
            yield return ("📱", "WhatsApp", t.WhatsApp.Trim(), "https://wa.me/" + d);
        }
        if (!string.IsNullOrWhiteSpace(t.EmailPrimary)) yield return ("✉️", L.T("Correo Oficial"), t.EmailPrimary.Trim(), "mailto:" + t.EmailPrimary.Trim());
        if (!string.IsNullOrWhiteSpace(t.EmailSecondary)) yield return ("✉️", L.T("Correo Secundario"), t.EmailSecondary.Trim(), "mailto:" + t.EmailSecondary.Trim());
        if (!string.IsNullOrWhiteSpace(t.Address)) yield return ("📍", L.T("Dirección"), t.Address.Trim(), null);
        if (!string.IsNullOrWhiteSpace(t.Website))
        {
            var url = t.Website.Trim();
            var href = url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? url : "https://" + url;
            yield return ("🌐", "Web", url, href);
        }
    }

    /// <summary>
    /// HTML de la firma profesional con estilos en línea y tablas (lo que mejor respetan Gmail, Outlook y Apple Mail):
    /// línea · logo · línea · empresa en dos colores · subtítulo · filas con icono, etiqueta y dato.
    /// </summary>
    public static string ProHtml(SignatureTemplate t, string logoImg)
    {
        string E(string s) => WebUtility.HtmlEncode(s);
        var accent = SafeColor(t.AccentColor, "#1A86C7");
        var c1 = SafeColor(t.NamePart1Color, "#D92B2B");
        var c2 = SafeColor(t.NamePart2Color, accent);
        var line = $"border-top:3px solid {accent};";
        var sb = new System.Text.StringBuilder();
        sb.Append("<div class=\"aurora-signature\" style=\"margin-top:16px\">");
        sb.Append("<table cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"border-collapse:collapse;font-family:'Segoe UI',Arial,sans-serif;font-size:13px;line-height:1.55;color:#333333;max-width:560px\">");
        if (logoImg.Length > 0)
            sb.Append($"<tr><td style=\"{line}padding:12px 0 12px 0\">{logoImg}</td></tr>");
        sb.Append($"<tr><td style=\"{line}padding:12px 0 0 0\">");
        var p1 = t.NamePart1.Trim(); var p2 = t.NamePart2.Trim();
        if (p1.Length + p2.Length > 0)
            sb.Append($"<div style=\"font-size:18px;font-weight:700;line-height:1.3\"><span style=\"color:{c1}\">{E(p1)}</span>{(p1.Length > 0 && p2.Length > 0 ? " " : "")}<span style=\"color:{c2}\">{E(p2)}</span></div>");
        if (!string.IsNullOrWhiteSpace(t.Subtitle))
            sb.Append($"<div style=\"font-size:13px;font-weight:700;color:{accent};text-transform:uppercase;letter-spacing:.3px;margin:4px 0 10px 0\">{E(t.Subtitle.Trim())}</div>");
        foreach (var (icon, label, value, href) in Rows(t))
        {
            var val = href == null ? E(value)
                : href.StartsWith("tel:") ? $"<a href=\"{E(href)}\" style=\"color:#333333;text-decoration:none\">{E(value)}</a>"
                : $"<a href=\"{E(href)}\" style=\"color:{accent};text-decoration:{(href.StartsWith("mailto:") ? "underline" : "none")}\">{E(value)}</a>";
            sb.Append($"<div style=\"margin:3px 0\"><span style=\"font-size:14px\">{icon}</span>&nbsp;<b style=\"color:#222222\">{E(label)}:</b> {val}</div>");
        }
        sb.Append("</td></tr></table></div>");
        return sb.ToString();
    }
}
