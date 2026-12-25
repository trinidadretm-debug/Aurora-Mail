using Microsoft.Win32;

namespace AuroraMail.Services;

/// <summary>
/// "Iniciar con Windows minimizado en la bandeja". En la versión sin empaquetar se usa la clave Run del usuario;
/// en el paquete MSIX se puede sustituir por una StartupTask (ver README).
/// </summary>
public static class StartupService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "AuroraMail";

    public static void Apply(bool enabled)
    {
        if (Data.AppPaths.Profile != null) return; // perfil de pruebas
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key == null) return;
            if (enabled) key.SetValue(Name, $"\"{Environment.ProcessPath}\" --tray");
            else key.DeleteValue(Name, throwOnMissingValue: false);
        }
        catch { }
    }
}
