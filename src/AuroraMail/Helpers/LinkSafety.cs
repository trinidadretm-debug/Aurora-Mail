using System.Net;
using System.Text.RegularExpressions;

namespace AuroraMail.Helpers;

/// <summary>Detecta enlaces engañosos y limpia del correo lo que navega solo.</summary>
public static class LinkSafety
{
    private static readonly Regex Active = new("<(meta|base|link)\\b[^>]*>|<(script|iframe|object|embed)\\b.*?(</\\2\\s*>|$)|</?(script|iframe|object|embed|form)\\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex Anchor = new("<a\\b[^>]*?href\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s>]+))[^>]*>(.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex Tags = new("<[^>]*>", RegexOptions.Compiled);
    private static readonly Regex DomainText = new("^(?:https?://)?((?:[\\w-]+\\.)+[a-z]{2,24})(?:[:/?#]\\S*)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Quita etiquetas que ejecutan, redirigen o incrustan contenido.</summary>
    public static string StripActive(string html) => Active.Replace(html, "");

    /// <summary>Motivo por el que un enlace no es de fiar, o null.</summary>
    public static string? Suspicious(Uri target, string? bodyHtml)
    {
        if (target.Scheme is not ("http" or "https")) return null;
        if (target.UserInfo.Length > 0) return L.T("La dirección lleva un nombre delante de «@» para disimular el sitio real.");
        if (IPAddress.TryParse(target.Host.Trim('[', ']'), out _)) return L.T("Lleva a una dirección numérica en vez de a un sitio con nombre.");
        if (target.IdnHost.Split('.').Any(p => p.StartsWith("xn--", StringComparison.OrdinalIgnoreCase))) return L.T("El nombre del sitio usa letras especiales que pueden imitar a otro.");
        if (bodyHtml == null) return null;
        foreach (Match m in Anchor.Matches(bodyHtml))
        {
            var href = WebUtility.HtmlDecode(m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value).Trim();
            if (!Uri.TryCreate(href, UriKind.Absolute, out var u) || u.AbsoluteUri != target.AbsoluteUri) continue;
            var shown = DomainText.Match(WebUtility.HtmlDecode(Tags.Replace(m.Groups[4].Value, "")).Trim());
            if (shown.Success && Root(shown.Groups[1].Value) != Root(target.Host))
                return L.F($"El texto muestra «{shown.Groups[1].Value}», pero el enlace lleva a otro sitio.");
        }
        return null;
    }

    /// <summary>Dominio principal aproximado: «mail.banco.com.do» → «banco.com.do».</summary>
    internal static string Root(string host)
    {
        var p = host.ToLowerInvariant().TrimEnd('.').Split('.');
        if (p.Length <= 2) return string.Join('.', p);
        bool twoPart = p[^1].Length == 2 && p[^2] is "com" or "co" or "org" or "net" or "gob" or "gov" or "edu" or "ac";
        return string.Join('.', p[^(twoPart ? 3 : 2)..]);
    }
}
