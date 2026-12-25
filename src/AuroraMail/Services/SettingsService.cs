using System.Text.Json;
using AuroraMail.Data;

namespace AuroraMail.Services;

public enum ThemeMode { System = 0, Light = 1, Dark = 2 }
public enum ListDensity { Comfortable = 0, Compact = 1 }

/// <summary>Preferencias de la app. Se guardan en JSON (la app no está empaquetada, así que no hay ApplicationData).</summary>
public class AppSettings
{
    public ThemeMode Theme { get; set; } = ThemeMode.System;
    public string AccentHex { get; set; } = "#8B9CFF";
    public ListDensity Density { get; set; } = ListDensity.Comfortable;

    public bool CloseToTray { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public bool BackgroundSync { get; set; } = true;
    public bool TrayNoticeShown { get; set; }

    public bool NotificationsEnabled { get; set; } = true;
    public bool NotificationPreview { get; set; } = true;
    public bool NotificationSound { get; set; } = true;
    public bool GroupNotifications { get; set; } = true;
    public bool NotificationsPaused { get; set; }
    public DateTime? DoNotDisturbUntil { get; set; }
    public int QuietHoursStart { get; set; } = -1; // hora 0-23, -1 = desactivado
    public int QuietHoursEnd { get; set; } = -1;

    public int UndoSendSeconds { get; set; } = 10;
    public bool BlockRemoteImages { get; set; } = true;

    // OAuth (ver README: cómo registrar la app en Google Cloud y Azure)
    public string GoogleClientId { get; set; } = "";
    public string GoogleClientSecret { get; set; } = "";
    public string MicrosoftClientId { get; set; } = "";

    // Asistente IA (la clave API se guarda en el Administrador de credenciales, no aquí)
    public bool AiEnabled { get; set; }
    public string AiProvider { get; set; } = "groq";
    public string AiBaseUrl { get; set; } = "https://api.groq.com/openai/v1";
    public string AiModel { get; set; } = "llama-3.3-70b-versatile";
    public string AiExtraInstructions { get; set; } = "";

    /// <summary>Correos a los que el usuario ha escrito desde Aurora Mail (sugerencias de Para/CC/CCO).</summary>
    public List<string> RecentRecipients { get; set; } = new();

    /// <summary>Agrupar la lista por conversación.</summary>
    public bool Conversations { get; set; }
    /// <summary>Pestañas Principal / Social / Promociones en Recibidos.</summary>
    public bool CategoryTabs { get; set; } = true;
    /// <summary>Segundos para deshacer al borrar, archivar o mover.</summary>
    public int UndoActionSeconds { get; set; } = 6;

    // VPN solo para Aurora Mail (las claves van en el Administrador de credenciales)
    public List<VpnProfile> VpnProfiles { get; set; } = new();
    public string VpnSelectedId { get; set; } = "";

    /// <summary>Dirección del archivo de versiones (JSON) para buscar actualizaciones. Vacío = desactivado.</summary>
    public string UpdateUrl { get; set; } = "https://github.com/trinidadretm-debug/Aurora-Mail/releases/latest/download/version.json";

    /// <summary>"es" o "en".</summary>
    public string Language { get; set; } = "";
    /// <summary>Última elección del instalador ya aplicada.</summary>
    public string InstallerLanguage { get; set; } = "";

    public double NavPaneWidth { get; set; } = 264;
    public double ListPaneWidth { get; set; } = 400;
}

public static class SettingsService
{
    private static readonly string FilePath = Path.Combine(AppPaths.DataDir, "settings.json");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static AppSettings Current { get; private set; } = new();
    public static event Action? Changed;

    /// <summary>Idioma: lo elegido al instalar manda una vez; después, lo que se cambie en Configuración.</summary>
    public static string ResolveLanguage()
    {
        try
        {
            var file = Path.Combine(AppContext.BaseDirectory, "language.txt"); // lo escribe el instalador: «en|fecha»
            if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: > 0 } chosen && chosen != Current.InstallerLanguage)
            {
                Current.InstallerLanguage = chosen;
                Current.Language = chosen.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "en" : "es";
                Save();
            }
        }
        catch { }
        if (Current.Language is "es" or "en") return Current.Language;
        return System.Globalization.CultureInfo.InstalledUICulture.TwoLetterISOLanguageName == "es" || File.Exists(MailDbContext.DbPath) ? "es" : "en";
    }

    public static void Load()
    {
        try
        {
            if (File.Exists(FilePath))
                Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch { Current = new(); }
    }

    public static void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            lock (Options)
            {
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Current, Options));
                File.Move(tmp, FilePath, overwrite: true); // nunca queda un archivo a medias
            }
        }
        catch { /* sin acceso a disco: se ignora */ }
        Changed?.Invoke();
    }

    /// <summary>¿Se pueden mostrar notificaciones ahora? (No molestar, pausa y horario silencioso propios).</summary>
    public static bool NotificationsAllowedNow()
    {
        var s = Current;
        if (!s.NotificationsEnabled || s.NotificationsPaused) return false;
        if (s.DoNotDisturbUntil is { } until && until > DateTime.Now) return false;
        if (s.QuietHoursStart >= 0 && s.QuietHoursEnd >= 0)
        {
            int h = DateTime.Now.Hour;
            bool inQuiet = s.QuietHoursStart <= s.QuietHoursEnd
                ? h >= s.QuietHoursStart && h < s.QuietHoursEnd
                : h >= s.QuietHoursStart || h < s.QuietHoursEnd;
            if (inQuiet) return false;
        }
        return true;
    }
}
