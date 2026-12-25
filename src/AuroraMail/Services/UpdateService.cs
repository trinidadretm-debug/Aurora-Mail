using AuroraMail.Helpers;
using System.Diagnostics;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AuroraMail.Data;

namespace AuroraMail.Services;

public record UpdateInfo(string Version, string Url, string Sha256, string? Notes);

/// <summary>Busca una versión nueva en la dirección configurada (JSON con version, url, sha256 y notes).</summary>
public static class UpdateService
{
    /// <summary>Huella del certificado con el que se firma el instalador.</summary>
    private const string Publisher = "A45AC61ED6A858D60DF2746548100106C8BF9C8E";
    private static readonly HttpClient Http = VpnService.CreateHttp(TimeSpan.FromMinutes(10));

    public static Version Current => typeof(UpdateService).Assembly.GetName().Version ?? new Version(1, 0);
    public static string CurrentText => Current.ToString(3);

    public static async Task<UpdateInfo?> CheckAsync()
    {
        var address = SettingsService.Current.UpdateUrl.Trim();
        if (address.Length == 0) return null;
        if (!address.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(L.T("La dirección debe empezar por https://"));
        var info = JsonSerializer.Deserialize<UpdateInfo>(await Http.GetStringAsync(address), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                   ?? throw new InvalidDataException(L.T("El archivo de versiones está vacío."));
        return Version.Parse(info.Version) > new Version(CurrentText) ? info : null;
    }

    /// <summary>Descarga el instalador, comprueba su huella y su firma, y lo abre.</summary>
    public static async Task InstallAsync(UpdateInfo info)
    {
        if (!info.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(L.T("La descarga debe ser https://"));
        var dir = Path.Combine(AppPaths.TempDir, "actualizar");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "AuroraMail-Setup.exe");
        await using (var fs = File.Create(file))
        await using (var net = await Http.GetStreamAsync(info.Url)) await net.CopyToAsync(fs);
        await using (var fs = File.OpenRead(file))
            if (!Convert.ToHexString(await SHA256.HashDataAsync(fs)).Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
            { fs.Close(); File.Delete(file); throw new InvalidDataException(L.T("La descarga no coincide con la publicada. No se ha instalado.")); }
        if (!SignedByPublisher(file)) { File.Delete(file); throw new InvalidDataException(L.T("El instalador no lleva la firma de Aurora Mail. No se ha instalado.")); }
        Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
    }

    internal static bool SignedByPublisher(string file)
    {
        try
        {
#pragma warning disable SYSLIB0057 // única forma de leer el firmante Authenticode
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(file));
#pragma warning restore SYSLIB0057
            // El certificado es propio: Windows responde «raíz no reconocida», pero solo si el contenido no se ha alterado.
            return cert.Thumbprint.Equals(Publisher, StringComparison.OrdinalIgnoreCase) && Verify(file) is 0 or unchecked((int)0x800B0109);
        }
        catch (CryptographicException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoW { public int Size; public IntPtr Path; public IntPtr Handle; public IntPtr Subject; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public int Size; public IntPtr Policy, Sip; public int Ui, Revocation, Union; public IntPtr File; public int StateAction; public IntPtr State, Url; public int Flags, UiContext; public IntPtr Signature;
    }
    [DllImport("wintrust.dll")] private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref TrustData data);

    private static int Verify(string file)
    {
        var path = Marshal.StringToHGlobalUni(file);
        var info = new FileInfoW { Size = Marshal.SizeOf<FileInfoW>(), Path = path };
        var pInfo = Marshal.AllocHGlobal(info.Size);
        try
        {
            Marshal.StructureToPtr(info, pInfo, false);
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
            var data = new TrustData { Size = Marshal.SizeOf<TrustData>(), Ui = 2, Union = 1, File = pInfo, Flags = 0x1000 /* sin descargas */ };
            return WinVerifyTrust(new IntPtr(-1), ref action, ref data);
        }
        finally { Marshal.FreeHGlobal(pInfo); Marshal.FreeHGlobal(path); }
    }
}
