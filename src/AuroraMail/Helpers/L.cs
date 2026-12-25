using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml.Markup;

namespace AuroraMail.Helpers;

/// <summary>
/// Idioma de la app. Los textos están escritos en español en el código; en inglés se buscan en Assets/en.json.
/// </summary>
public static class L
{
    private static Dictionary<string, string> _map = new();
    public static string Language { get; private set; } = "es";
    public static bool English => Language == "en";

    /// <summary>Se llama antes de crear ninguna pantalla.</summary>
    public static void Init(string language)
    {
        Language = language == "en" ? "en" : "es";
        try
        {
            if (English) _map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Assets", "en.json"))) ?? new();
            // Fechas en el idioma de la app; si Windows ya usa ese idioma se respeta su formato regional.
            if (CultureInfo.CurrentCulture.TwoLetterISOLanguageName != Language)
            {
                var c = CultureInfo.GetCultureInfo(English ? "en-GB" : "es-DO");
                CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = c;
                CultureInfo.CurrentUICulture = CultureInfo.DefaultThreadCurrentUICulture = c;
            }
            Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = English ? "en-US" : "es-ES"; // selectores de fecha y menús de Windows
        }
        catch (Exception ex) { App.Log(ex); }
    }

    public static string T(string es) => _map.TryGetValue(es, out var en) ? en : es;
    public static string F(FormattableString s) => string.Format(CultureInfo.CurrentCulture, T(s.Format), s.GetArguments());

    /// <summary>El asunto vacío se guarda siempre en español; aquí se muestra en el idioma de la app.</summary>
    public static string Subject(string s) => s == "(sin asunto)" ? T(s) : s;
}

/// <summary>Texto traducible en XAML: {h:T Es='Redactar'}.</summary>
[MarkupExtensionReturnType(ReturnType = typeof(string))]
public sealed class T : MarkupExtension
{
    public string Es { get; set; } = "";
    protected override object ProvideValue() => L.T(Es);
}
