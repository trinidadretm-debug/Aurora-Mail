using System.Net;
using System.Text.RegularExpressions;

namespace AuroraMail.Helpers;

public static class TextUtil
{
    private static readonly Regex Tags = new("<[^>]*>", RegexOptions.Compiled);
    private static readonly Regex Blocks = new("<(script|style|head)[^>]*>.*?</\\1>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex Spaces = new("\\s+", RegexOptions.Compiled);
    private static readonly Regex OpenBlock = new("<(script|style|head)\\b.*$", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex OpenTag = new("<[^>]*$", RegexOptions.Compiled);

    /// <summary>
    /// Vista previa limpia de una línea: algunos remitentes envían el HTML como "texto"
    /// y la lista mostraba «&lt;!DOCTYPE html&gt; &lt;html&gt;…».
    /// </summary>
    public static string CleanPreview(string? s, int max = 220)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.Contains('<'))
        {
            s = Blocks.Replace(s, " ");
            s = OpenBlock.Replace(s, " ");   // <head>/<style>/<script> sin cerrar (vista previa cortada): fuera hasta el final
            s = Tags.Replace(s, " ");
            s = OpenTag.Replace(s, " ");     // etiqueta cortada al final («<meta name=…»)
        }
        s = WebUtility.HtmlDecode(s);
        s = Spaces.Replace(s, " ").Trim();
        return s.Length > max ? s[..max] : s;
    }
}
