using AuroraMail.Data;
using AuroraMail.Helpers;
using AuroraMail.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;

namespace AuroraMail.Views;

/// <summary>
/// Web oficial de Proton VPN dentro de la app: el usuario entra en ella (la contraseña solo la ve Proton) y, al
/// descargar un archivo WireGuard, Aurora Mail lo recoge y deja el país listo. Con datos de navegación propios.
/// </summary>
public sealed class ProtonWindow : Window
{
    private const string Start = "https://account.protonvpn.com/downloads";
    private static ProtonWindow? _open;
#if DEBUG
    internal static string? TestUrl;
    internal static ProtonWindow? Current => _open;
    internal CoreWebView2 TestCore => _web.CoreWebView2;
#endif

    private readonly WebView2 _web = new();
    private readonly TextBlock _address = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly InfoBar _info = new() { IsOpen = true, IsClosable = false };

    public static void Open()
    {
        if (_open == null) { _open = new ProtonWindow(); }
        _open.Activate();
    }

    private ProtonWindow()
    {
        Title = "Proton VPN";
        SystemBackdrop = new MicaBackdrop();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "aurora.ico"));
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1150, 860));

        var back = new Button { Content = L.T("Atrás") };
        back.Click += (_, _) => { if (_web.CoreWebView2?.CanGoBack == true) _web.CoreWebView2.GoBack(); };
        var home = new Button { Content = L.T("Ir a las descargas") };
        home.Click += (_, _) => _web.CoreWebView2?.Navigate(Start);
        var forget = new Button { Content = L.T("Olvidar la sesión") };
        forget.Click += async (_, _) =>
        {
            if (_web.CoreWebView2 is not { } core) return;
            await core.Profile.ClearBrowsingDataAsync();
            core.Navigate(Start);
        };
        var bar = new Grid { ColumnSpacing = 8, Padding = new Thickness(10, 6, 10, 6) };
        for (int i = 0; i < 4; i++) bar.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        Grid.SetColumn(home, 1); Grid.SetColumn(_address, 2); Grid.SetColumn(forget, 3);
        foreach (var e in new FrameworkElement[] { back, home, _address, forget }) bar.Children.Add(e);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(_info, 1); Grid.SetRow(_web, 2);
        root.Children.Add(bar); root.Children.Add(_info); root.Children.Add(_web);
        Content = root;
        ThemeService.Register(this);
        Closed += (_, _) => { _open = null; _web.Close(); };
        Tell(InfoBarSeverity.Informational, L.T("Entra con tu cuenta de Proton o crea una gratis. En «WireGuard configuration» elige un servidor gratis y descárgalo: Aurora Mail lo añade solo."));
        root.Loaded += async (_, _) => await InitAsync();
    }

    private void Tell(InfoBarSeverity severity, string text, VpnProfile? ready = null)
    {
        _info.Severity = severity;
        _info.Message = text;
        _info.ActionButton = null;
        if (ready == null) return;
        var b = new Button { Content = L.T("Conectar") };
        b.Click += async (_, _) => { Close(); await VpnService.TurnOnAsync(ready); };
        _info.ActionButton = b;
    }

    private bool _started;
    private async Task InitAsync()
    {
        if (_started) return;
        _started = true;
        try
        {
            // Perfil propio: la sesión de Proton no se mezcla con el visor de correos.
            // Se reutiliza el entorno del visor: con otro de opciones distintas, WebView2 no arranca.
            var env = App.Main?.WebEnvironment ?? await CoreWebView2Environment.CreateAsync();
            var options = env.CreateCoreWebView2ControllerOptions();
            options.ProfileName = "proton";
            await _web.EnsureCoreWebView2Async(env, options);
            var core = _web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.SourceChanged += (_, _) => _address.Text = core.Source;
            // Aquí solo se abre Proton: así la ventana no puede acabar en una página que lo imite.
            core.NavigationStarting += (_, e) =>
            {
                if (IsProton(e.Uri)) return;
                e.Cancel = true;
                if (e.IsUserInitiated) OpenOutside(e.Uri);
            };
            core.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (IsProton(e.Uri)) core.Navigate(e.Uri);
                else if (e.IsUserInitiated) OpenOutside(e.Uri);
            };
            core.DownloadStarting += (_, e) => Collect(e);
#if DEBUG
            if (TestUrl != null) { core.Navigate(TestUrl); return; }
#endif
            core.Navigate(Start);
        }
        catch (Exception ex) { App.Log(ex); Tell(InfoBarSeverity.Error, L.T("No se pudo mostrar: ") + ex.Message); }
    }

    internal static bool IsProton(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u)) return false;
#if DEBUG
        if (TestUrl != null && uri == TestUrl) return true;
#endif
        return u.Scheme == "https" && u.IsDefaultPort && u.UserInfo.Length == 0 &&
               new[] { "proton.me", "protonvpn.com" }.Any(d => u.Host == d || u.Host.EndsWith("." + d, StringComparison.Ordinal));
    }

    private static void OpenOutside(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme == "https") _ = Windows.System.Launcher.LaunchUriAsync(u);
    }

    /// <summary>El archivo lleva una clave privada: pasa por la carpeta temporal de la app y se borra al importarlo.</summary>
    private void Collect(CoreWebView2DownloadStartingEventArgs e)
    {
        var name = Path.GetFileName(e.ResultFilePath);
        e.Handled = true;
        if (!name.EndsWith(".conf", StringComparison.OrdinalIgnoreCase))
        {
            e.Cancel = true;
            Tell(InfoBarSeverity.Warning, L.T("Esa descarga no es un archivo WireGuard (.conf). Aurora Mail no necesita el programa de Proton."));
            return;
        }
        Directory.CreateDirectory(AppPaths.TempDir);
        var file = Path.Combine(AppPaths.TempDir, $"proton-{Guid.NewGuid():N}.conf");
        e.ResultFilePath = file;
        var op = e.DownloadOperation;
        op.StateChanged += (_, _) =>
        {
            if (op.State == CoreWebView2DownloadState.InProgress) return;
            try
            {
                if (op.State != CoreWebView2DownloadState.Completed) throw new IOException(op.InterruptReason.ToString());
                if (new FileInfo(file).Length > 100_000) throw new InvalidDataException(name);
                var p = VpnService.Import(name, File.ReadAllText(file));
                Tell(InfoBarSeverity.Success, L.F($"Listo: {VpnService.CountryName(p.Country)}. Puedes descargar otro país o conectar ya."), p);
            }
            catch (Exception ex) { Tell(InfoBarSeverity.Error, L.T("No se pudo añadir el archivo: ") + ex.Message); }
            finally { try { File.Delete(file); } catch (IOException ex) { App.Log(ex); } }
        };
    }
}
