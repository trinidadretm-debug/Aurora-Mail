using AuroraMail.Helpers;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AuroraMail.Data;

namespace AuroraMail.Services;

/// <summary>Una salida VPN configurada. El archivo WireGuard (contiene la clave privada) va en el Administrador de credenciales.</summary>
public class VpnProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "";
    /// <summary>Código ISO de dos letras (DO, NL…).</summary>
    public string Country { get; set; } = "";
}

public enum VpnState { Off, Connecting, On, Down }

/// <summary>La VPN está encendida pero no conectada: el correo espera en vez de salir por la conexión normal.</summary>
public class VpnDownException(string message) : IOException(message);

/// <summary>
/// VPN solo para Aurora Mail. wireproxy (WireGuard en espacio de usuario) abre un proxy SOCKS5 local con contraseña
/// y el correo, las imágenes remotas y el asistente salen por él. No cambia la red de Windows ni pide administrador.
/// </summary>
public static class VpnService
{
    /// <summary>Países del plan gratis de Proton VPN (ayuda oficial, diciembre de 2026).</summary>
    public static readonly string[] FreeCountries = { "NL", "US", "CA", "MX", "CH", "NO", "PL", "RO", "JP", "SG" };

    public static readonly Dictionary<string, string> Countries = new()
    {
        ["DO"] = "República Dominicana", ["NL"] = "Países Bajos", ["US"] = "Estados Unidos", ["CA"] = "Canadá", ["MX"] = "México",
        ["CH"] = "Suiza", ["NO"] = "Noruega", ["PL"] = "Polonia", ["RO"] = "Rumanía", ["JP"] = "Japón", ["SG"] = "Singapur",
        ["ES"] = "España", ["DE"] = "Alemania", ["FR"] = "Francia", ["GB"] = "Reino Unido", ["IT"] = "Italia", ["PT"] = "Portugal",
        ["BE"] = "Bélgica", ["SE"] = "Suecia", ["PR"] = "Puerto Rico", ["CO"] = "Colombia", ["PA"] = "Panamá", ["CR"] = "Costa Rica",
        ["BR"] = "Brasil", ["AR"] = "Argentina", ["CL"] = "Chile", ["PE"] = "Perú", ["AU"] = "Australia", ["HK"] = "Hong Kong"
    };
    public static string CountryName(string code) => Countries.TryGetValue(code, out var n) ? Helpers.L.T(n) : code.Length > 0 ? code : L.T("País sin indicar");

    public static event Action? Changed;
    public static VpnState State { get; private set; }
    public static string Status { get; private set; } = L.T("Apagada");
    public static string? ExitIp { get; private set; }
    public static string? ExitCountry { get; private set; }
    /// <summary>El usuario la encendió: hasta que la apague, nada sale por la conexión normal.</summary>
    public static bool Enabled { get; private set; }

    private static readonly SemaphoreSlim Switch = new(1, 1);
    private static Process? _process;
    private static int _port;
    private static NetworkCredential _credential = new();
    private static CancellationTokenSource? _monitor;

    public static VpnProfile? Selected
    {
        get
        {
            var s = SettingsService.Current;
            return s.VpnProfiles.FirstOrDefault(p => p.Id == s.VpnSelectedId) ?? s.VpnProfiles.FirstOrDefault();
        }
    }

    // ---------- Perfiles ----------

    /// <summary>Importa un .conf de WireGuard. Solo se conservan las claves conocidas: nada del archivo se ejecuta.</summary>
    public static VpnProfile Import(string fileName, string text)
    {
        var conf = Normalize(text);
        var p = new VpnProfile { Country = GuessCountry(fileName, text) };
        p.Name = Path.GetFileNameWithoutExtension(fileName);
        CredentialService.Save(0, "vpn-" + p.Id, conf);
        SettingsService.Current.VpnProfiles.Add(p);
        if (SettingsService.Current.VpnProfiles.Count == 1) SettingsService.Current.VpnSelectedId = p.Id;
        SettingsService.Save();
        Changed?.Invoke();
        return p;
    }

    public static async Task RemoveAsync(VpnProfile p)
    {
        if (Enabled && Selected?.Id == p.Id) await TurnOffAsync();
        CredentialService.Remove(0, "vpn-" + p.Id);
        SettingsService.Current.VpnProfiles.Remove(p);
        SettingsService.Save();
        Changed?.Invoke();
    }

    private static readonly string[] InterfaceKeys = { "PrivateKey", "Address", "DNS", "MTU" };
    private static readonly string[] PeerKeys = { "PublicKey", "PreSharedKey", "Endpoint", "AllowedIPs", "PersistentKeepalive" };

    internal static string Normalize(string text)
    {
        var iface = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var peer = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<string>>? cur = null;
        int peers = 0;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Split('#')[0].Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('['))
            {
                if (line.Equals("[Interface]", StringComparison.OrdinalIgnoreCase)) cur = iface;
                else if (line.Equals("[Peer]", StringComparison.OrdinalIgnoreCase)) cur = ++peers == 1 ? peer : null;
                else cur = null;
                continue;
            }
            var eq = line.IndexOf('=');
            if (cur == null || eq < 1) continue;
            var key = line[..eq].Trim();
            var known = (cur == iface ? InterfaceKeys : PeerKeys).FirstOrDefault(k => k.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (known == null) continue;
            if (!cur.TryGetValue(known, out var values)) cur[known] = values = new();
            values.Add(line[(eq + 1)..].Trim());
        }
        foreach (var (section, key) in new[] { (iface, "PrivateKey"), (iface, "Address"), (peer, "PublicKey"), (peer, "Endpoint") })
            if (!section.ContainsKey(key)) throw new FormatException(L.F($"El archivo no es una configuración WireGuard completa (falta {key})."));
        if (!iface.ContainsKey("DNS")) iface["DNS"] = new() { "1.1.1.1" };
        if (!peer.ContainsKey("AllowedIPs")) peer["AllowedIPs"] = new() { "0.0.0.0/0" };
        if (!peer.ContainsKey("PersistentKeepalive")) peer["PersistentKeepalive"] = new() { "25" };
        var sb = new StringBuilder("[Interface]\n");
        foreach (var (k, v) in iface) sb.Append(k).Append(" = ").Append(string.Join(", ", v)).Append('\n');
        sb.Append("\n[Peer]\n");
        foreach (var (k, v) in peer) sb.Append(k).Append(" = ").Append(string.Join(", ", v)).Append('\n');
        return sb.ToString();
    }

    /// <summary>País según el nombre del servidor (Proton: «NL-FREE#12», «wg-US-FREE-3.conf»).</summary>
    internal static string GuessCountry(string fileName, string text)
    {
        foreach (var source in new[] { Path.GetFileNameWithoutExtension(fileName), text })
        {
            foreach (Match m in Regex.Matches(source, @"(?<![A-Za-z])([A-Z]{2})(?=[-_#])"))
                if (Countries.ContainsKey(m.Groups[1].Value)) return m.Groups[1].Value;
            foreach (var (code, name) in Countries)
                if (Regex.IsMatch(source, @"\b" + Regex.Escape(name) + @"\b", RegexOptions.IgnoreCase)) return code;
        }
        var stem = Path.GetFileNameWithoutExtension(fileName).ToUpperInvariant();
        return Countries.ContainsKey(stem) ? stem : Regex.IsMatch(fileName, @"\b(rd|dominican)", RegexOptions.IgnoreCase) ? "DO" : "";
    }

    // ---------- Encender / apagar ----------

    public static async Task TurnOnAsync(VpnProfile profile)
    {
        await Switch.WaitAsync();
        try
        {
            Enabled = true; // desde aquí nada sale por la conexión normal
            SettingsService.Current.VpnSelectedId = profile.Id;
            SettingsService.Save();
            StopProcess();
            Set(VpnState.Connecting, L.F($"Conectando con {CountryName(profile.Country)}…"));
            await MailService.RestartAllAsync(); // corta las conexiones abiertas sin VPN
            await ConnectAsync(profile);
        }
        finally { Switch.Release(); }
        MailService.WakeAll();
    }

    public static async Task TurnOffAsync()
    {
        await Switch.WaitAsync();
        try
        {
            Enabled = false;
            StopProcess();
            Set(VpnState.Off, L.T("Apagada"));
            await MailService.RestartAllAsync();
        }
        finally { Switch.Release(); }
    }

    /// <summary>Al salir de la app.</summary>
    public static void Shutdown() => StopProcess();

    private static void Set(VpnState state, string status)
    {
        State = state; Status = status;
        if (state != VpnState.On) { ExitIp = null; ExitCountry = null; }
        Changed?.Invoke();
    }

    private static async Task ConnectAsync(VpnProfile profile)
    {
        try
        {
            var conf = CredentialService.Get(0, "vpn-" + profile.Id) ?? throw new InvalidOperationException(L.T("Falta la configuración de este país: vuelve a cargar el archivo."));
            await Task.Run(() => StartProcess(conf)); // espera a que abra el puerto: fuera de la interfaz
            string? error = null;
            for (int i = 0; i < 4; i++)
            {
                if (_process is not { HasExited: false }) { error = L.T("el componente VPN se cerró (¿configuración no válida?)"); break; }
                try
                {
                    (ExitIp, ExitCountry) = await ProbeAsync();
                    State = VpnState.On;
                    var real = string.IsNullOrEmpty(ExitCountry) ? "" : CountryName(ExitCountry);
                    Set(VpnState.On, L.F($"Conectada · {real} · {ExitIp}"));
                    App.Trace($"VPN conectada: salida por {ExitCountry}");
                    StartMonitor(profile);
                    return;
                }
                catch (Exception ex) { error = ex is OperationCanceledException ? L.T("el servidor no responde") : (ex.InnerException ?? ex).Message; }
                await Task.Delay(700);
            }
            throw new IOException(error);
        }
        catch (Exception ex)
        {
            Set(VpnState.Down, L.T("Sin conexión VPN: ") + ex.Message);
            App.Trace("VPN: " + ex.Message);
            StartMonitor(profile);
        }
    }

    private static void StartProcess(string conf)
    {
        StopProcess();
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start(); _port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        _credential = new NetworkCredential("aurora", Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
        // Contraseña por sesión: otros programas del equipo no pueden usar el túnel.
        var full = conf + $"\n[Socks5]\nBindAddress = 127.0.0.1:{_port}\nUsername = {_credential.UserName}\nPassword = {_credential.Password}\n";
        Directory.CreateDirectory(AppPaths.TempDir);
        var file = Path.Combine(AppPaths.TempDir, "vpn-" + Guid.NewGuid().ToString("N") + ".conf");
        File.WriteAllText(file, full);
        try
        {
            var p = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "vpn", "wireproxy.exe"), new[] { "-s", "-c", file })
            { UseShellExecute = false, CreateNoWindow = true }) ?? throw new InvalidOperationException(L.T("No se pudo iniciar el componente VPN."));
            KillWithApp.Add(p);
            _process = p;
            // wireproxy lee el archivo al arrancar; en cuanto abre el puerto se borra (contiene la clave privada).
            for (int i = 0; i < 50 && !p.HasExited && !PortOpen(_port); i++) Thread.Sleep(100);
        }
        finally { try { File.Delete(file); } catch { } }
    }

    private static bool PortOpen(int port)
    {
        try { using var c = new System.Net.Sockets.TcpClient(); return c.ConnectAsync(IPAddress.Loopback, port).Wait(200); } catch { return false; }
    }

    private static void StopProcess()
    {
        _monitor?.Cancel(); _monitor = null;
        var p = _process; _process = null;
        try { if (p is { HasExited: false }) p.Kill(); } catch { }
        p?.Dispose();
    }

    internal static string ProbeUrl = "https://www.cloudflare.com/cdn-cgi/trace";

    private static async Task<(string Ip, string Country)> ProbeAsync()
    {
        // Página de diagnóstico de Cloudflare: devuelve la IP y el país con los que se sale.
        using var http = new HttpClient(new SocketsHttpHandler { Proxy = new WebProxy($"socks5://127.0.0.1:{_port}") { Credentials = _credential }, UseProxy = true })
        { Timeout = TimeSpan.FromSeconds(8) };
        var text = await http.GetStringAsync(ProbeUrl);
        string Field(string k) => text.Split('\n').FirstOrDefault(x => x.StartsWith(k + "="))?[(k.Length + 1)..].Trim() ?? "";
        return (Field("ip"), Field("loc"));
    }

    /// <summary>Vigila el túnel y lo levanta de nuevo si se cae, mientras el usuario no lo apague.</summary>
    private static void StartMonitor(VpnProfile profile)
    {
        _monitor?.Cancel();
        var cts = _monitor = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            int fails = 0;
            while (!cts.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(State == VpnState.On ? 45 : 20), cts.Token); } catch { return; }
                if (State == VpnState.On && _process is { HasExited: false })
                {
                    try { await ProbeAsync(); fails = 0; continue; }
                    catch { if (++fails < 2) continue; }
                }
                await Switch.WaitAsync();
                try
                {
                    if (cts.IsCancellationRequested || !Enabled) return;
                    Set(VpnState.Connecting, L.F($"Reconectando con {CountryName(profile.Country)}…"));
                    await ConnectAsync(profile); // crea un vigilante nuevo
                }
                catch (Exception ex) { App.Log(ex); }
                finally { Switch.Release(); }
                MailService.WakeAll();
                return;
            }
        });
    }

    // ---------- Uso desde el resto de la app ----------

    /// <summary>Proxy para IMAP/SMTP; null con la VPN apagada. Encendida pero caída, lanza <see cref="VpnDownException"/>.</summary>
    public static MailKit.Net.Proxy.IProxyClient? MailProxy()
    {
        if (!Enabled) return null;
        if (State != VpnState.On) throw new VpnDownException(State == VpnState.Connecting ? L.T("esperando a la VPN") : L.T("la VPN está caída; el correo espera para no salir sin ella"));
        return new MailKit.Net.Proxy.Socks5Client("127.0.0.1", _port, _credential);
    }

    private sealed class DynamicProxy : IWebProxy
    {
        public ICredentials? Credentials { get => _credential; set { } }
        // Encendida pero caída: apunta a un puerto cerrado para que falle en vez de salir sin VPN.
        public Uri? GetProxy(Uri destination) => Enabled ? new Uri($"socks5://127.0.0.1:{(State == VpnState.On ? _port : 1)}") : HttpClient.DefaultProxy.GetProxy(destination);
        public bool IsBypassed(Uri host) => host.IsLoopback || !Enabled && HttpClient.DefaultProxy.IsBypassed(host);
    }

    /// <summary>Cliente HTTP que respeta la VPN (asistente IA, inicio de sesión, imágenes remotas, actualizaciones).</summary>
    public static HttpClient CreateHttp(TimeSpan timeout) =>
        new(new SocketsHttpHandler { Proxy = new DynamicProxy(), UseProxy = true, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = timeout };

    /// <summary>Objeto de trabajo de Windows: si Aurora Mail se cierra o falla, el proceso de la VPN también termina.</summary>
    private static class KillWithApp
    {
        private static readonly IntPtr Job = Create();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObjectW(IntPtr a, string? n);
        [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int cls, IntPtr info, uint len);
        [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        private static IntPtr Create()
        {
            var job = CreateJobObjectW(IntPtr.Zero, null);
            // JOBOBJECT_EXTENDED_LIMIT_INFORMATION (144 bytes en x64); LimitFlags en el byte 16 = KILL_ON_JOB_CLOSE
            var info = Marshal.AllocHGlobal(144);
            for (int i = 0; i < 144; i++) Marshal.WriteByte(info, i, 0);
            Marshal.WriteInt32(info, 16, 0x2000);
            SetInformationJobObject(job, 9, info, 144);
            Marshal.FreeHGlobal(info);
            return job;
        }

        public static void Add(Process p) { try { AssignProcessToJobObject(Job, p.Handle); } catch { } }
    }
}
