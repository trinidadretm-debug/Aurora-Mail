namespace AuroraMail.Helpers;

/// <summary>Protección de adjuntos: marca de «viene de internet» y tipos que pueden ejecutar código.</summary>
public static class AttachmentSafety
{
    private static readonly HashSet<string> Dangerous = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".scr", ".pif", ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".msi", ".msp",
        ".msix", ".msixbundle", ".appx", ".appxbundle", ".appinstaller", ".application", ".jar", ".jnlp", ".reg", ".lnk", ".url", ".website", ".cpl",
        ".dll", ".sys", ".inf", ".gadget", ".chm", ".hlp", ".scf", ".library-ms", ".search-ms", ".settingcontent-ms", ".iso", ".img", ".vhd", ".vhdx",
        ".docm", ".dotm", ".xlsm", ".xltm", ".xlam", ".xll", ".pptm", ".ppam", ".one", ".html", ".htm", ".svg", ".mht", ".mhtml", ".xhtml", ".py", ".rdp"
    };

    public static bool IsDangerous(string name) => Dangerous.Contains(Path.GetExtension(name.TrimEnd('.', ' ')));

    /// <summary>Marca el archivo como descargado de internet: Windows y Office lo abren con sus protecciones.</summary>
    public static void MarkFromInternet(string path)
    {
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
        catch { /* unidad sin flujos alternativos (FAT/exFAT) */ }
    }

    private static readonly string[] Previewable = { ".pdf", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".txt" };
    public static bool CanPreview(string name) => Previewable.Contains(Path.GetExtension(name).ToLowerInvariant());
}
