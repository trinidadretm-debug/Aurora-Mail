using AuroraMail.Helpers;
using AuroraMail.Data;
using AuroraMail.Models;
using AuroraMail.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace AuroraMail.Views;

/// <summary>Asistente "Agregar cuenta": elegir proveedor → iniciar sesión (OAuth) o datos IMAP/SMTP → probar → guardar.</summary>
public sealed class AddAccountDialog : ContentDialog
{
    public static readonly string[] AccountColors =
        { "#8B9CFF", "#F28B82", "#81C995", "#FDD663", "#78D9EC", "#C58AF9", "#FCAD70", "#FF8BCB" };

    public Account? CreatedAccount { get; private set; }

    private ProviderPreset _preset = ProviderPresets.Other;
    private OAuthResult? _oauth;
    private string _color = AccountColors[0];

    private readonly StackPanel _providerPage = new() { Spacing = 12 };
    private readonly StackPanel _formPage = new() { Spacing = 10, Visibility = Visibility.Collapsed };
    private readonly TextBlock _hint = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8 };
    private readonly TextBox _name = new() { Header = L.T("Tu nombre"), PlaceholderText = L.T("Nombre que verán los destinatarios") };
    private readonly TextBox _email = new() { Header = L.T("Correo electrónico"), PlaceholderText = "tu@dominio.com" };
    private readonly PasswordBox _password = new() { Header = L.T("Contraseña (o contraseña de aplicación)") };
    private readonly TextBox _alias = new() { Header = L.T("Alias (opcional)"), PlaceholderText = L.T("Trabajo, Personal…") };
    private readonly Button _oauthButton = new() { HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(12, 10, 12, 10) };
    private readonly TextBlock _oauthStatus = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _imapHost = new() { Header = L.T("Servidor entrante (IMAP)") };
    private readonly NumberBox _imapPort = new() { Header = L.T("Puerto"), Value = 993, Minimum = 1, Maximum = 65535, Width = 110 };
    private readonly ComboBox _imapSec = SecurityCombo();
    private readonly TextBox _user = new() { Header = L.T("Usuario IMAP (si no es el correo)") };
    private readonly TextBox _smtpHost = new() { Header = L.T("Servidor saliente (SMTP)") };
    private readonly NumberBox _smtpPort = new() { Header = L.T("Puerto"), Value = 587, Minimum = 1, Maximum = 65535, Width = 110 };
    private readonly ComboBox _smtpSec = SecurityCombo();
    private readonly TextBox _smtpUser = new() { Header = L.T("Usuario SMTP (si es distinto)") };
    private readonly CheckBox _unified = new() { Content = L.T("Incluir en la bandeja unificada"), IsChecked = true };
    private readonly InfoBar _status = new() { IsClosable = false };
    private readonly Expander _serverExpander = new() { Header = L.T("Configuración del servidor"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel _colorRow = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly TextBlock _colorLabel = new() { Text = L.T("Color de la cuenta"), FontSize = 12, Margin = new Thickness(0, 4, 0, 0) };
    private readonly StackPanel _passwordSection = new() { Spacing = 10 };

    public AddAccountDialog()
    {
        Title = L.T("Agregar una cuenta");
        CloseButtonText = L.T("Cancelar");
        DefaultButton = ContentDialogButton.Primary;
        Resources["ContentDialogMaxWidth"] = 640.0;
        BuildProviderPage();
        BuildFormPage();
        Content = new ScrollViewer
        {
            MaxHeight = 620, Width = 560,
            Content = new StackPanel { Children = { _providerPage, _formPage }, Padding = new Thickness(0, 0, 14, 0) }
        };
        ShowProviders();
        PrimaryButtonClick += OnPrimary;
        SecondaryButtonClick += (_, e) => { e.Cancel = true; ShowProviders(); };
    }

    private static ComboBox SecurityCombo()
    {
        var c = new ComboBox { Header = L.T("Seguridad"), Width = 150 };
        c.Items.Add("SSL/TLS"); c.Items.Add("STARTTLS"); c.Items.Add(L.T("Ninguna")); c.Items.Add(L.T("Automática"));
        c.SelectedIndex = 0;
        return c;
    }

    private void BuildProviderPage()
    {
        _providerPage.Children.Add(new TextBlock { Text = L.T("Elige tu proveedor de correo"), Opacity = 0.8 });
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        for (int i = 0; i < 3; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < ProviderPresets.All.Length; i += 3) grid.RowDefinitions.Add(new RowDefinition());
        int idx = 0;
        foreach (var p in ProviderPresets.All)
        {
            var tile = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(14), CornerRadius = new CornerRadius(12), MinHeight = 92
            };
            var badge = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left, Width = 30, Height = 30, CornerRadius = new CornerRadius(8), Background = ThemeService.Brush(p.Color),
                Child = new TextBlock { Text = p.Name[..1], FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
            var sub = p.OAuth != AuthKind.Password ? "OAuth 2.0" : p.Id is "other" or "exchange" ? "IMAP / SMTP" : p.Id == "claro" ? L.T("Usuario y contraseña") : L.T("Contraseña de app");
            tile.Content = new StackPanel
            {
                Spacing = 6,
                Children = { badge, new TextBlock { Text = p.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                             new TextBlock { Text = sub, FontSize = 11, Opacity = 0.7 } }
            };
            var preset = p;
            tile.Click += (_, _) => ShowForm(preset);
            Grid.SetColumn(tile, idx % 3);
            Grid.SetRow(tile, idx / 3);
            grid.Children.Add(tile);
            idx++;
        }
        _providerPage.Children.Add(grid);
    }

    private void BuildFormPage()
    {
        // Nombres accesibles distintos (lectores de pantalla): hay dos "Puerto" y dos "Seguridad".
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_imapPort, L.T("Puerto IMAP"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_smtpPort, L.T("Puerto SMTP"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_imapSec, L.T("Seguridad IMAP"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_smtpSec, L.T("Seguridad SMTP"));
        _formPage.Children.Add(_hint);
        _oauthButton.Click += async (_, _) => await OAuthSignInAsync();
        _formPage.Children.Add(_oauthButton);
        _formPage.Children.Add(_oauthStatus);
        _formPage.Children.Add(_name);
        _formPage.Children.Add(_email);
        _passwordSection.Children.Add(_password);
        _formPage.Children.Add(_passwordSection);
        _formPage.Children.Add(_alias);

        _formPage.Children.Add(_colorLabel);
        foreach (var c in AccountColors)
        {
            var color = c;
            var b = new Button
            {
                Width = 30, Height = 30, Padding = new Thickness(0), CornerRadius = new CornerRadius(15),
                Background = ThemeService.Brush(c), BorderThickness = new Thickness(c == _color ? 3 : 0), Tag = c
            };
            b.Click += (_, _) => SelectColor(color);
            _colorRow.Children.Add(b);
        }
        _formPage.Children.Add(_colorRow);
        _formPage.Children.Add(_unified);

        var server = new StackPanel { Spacing = 10 };
        server.Children.Add(Row(_imapHost, _imapPort, _imapSec));
        server.Children.Add(_user);
        server.Children.Add(Row(_smtpHost, _smtpPort, _smtpSec));
        server.Children.Add(_smtpUser);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var detect = new Button { Content = L.T("Autodetectar servidor") };
        detect.Click += async (_, _) => await AutodetectAsync();
        var test = new Button { Content = L.T("Probar conexión") };
        test.Click += async (_, _) => await TestAsync();
        actions.Children.Add(detect);
        actions.Children.Add(test);
        server.Children.Add(actions);
        _serverExpander.Content = server;
        _formPage.Children.Add(_serverExpander);
        _formPage.Children.Add(_status);
        _status.IsOpen = false;
    }

    private static Grid Row(FrameworkElement a, FrameworkElement b, FrameworkElement c)
    {
        var g = new Grid { ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(b, 1); Grid.SetColumn(c, 2);
        g.Children.Add(a); g.Children.Add(b); g.Children.Add(c);
        return g;
    }

    private void SelectColor(string c)
    {
        _color = c;
        foreach (var child in _colorRow.Children.OfType<Button>())
            child.BorderThickness = new Thickness((string)child.Tag == c ? 3 : 0);
    }

    private void ShowProviders()
    {
        _providerPage.Visibility = Visibility.Visible;
        _formPage.Visibility = Visibility.Collapsed;
        PrimaryButtonText = "";
        SecondaryButtonText = "";
        Title = L.T("Agregar una cuenta");
    }

    private void ShowForm(ProviderPreset p)
    {
        _preset = p;
        _oauth = null;
        Title = p.Name;
        _providerPage.Visibility = Visibility.Collapsed;
        _formPage.Visibility = Visibility.Visible;
        PrimaryButtonText = L.T("Conectar");
        SecondaryButtonText = L.T("Atrás");
        _hint.Text = p.Hint;
        SelectColor(p.Id == "other" ? AccountColors[0] : AccountColors[Array.IndexOf(ProviderPresets.All, p) % AccountColors.Length]);

        bool supportsOAuth = p.OAuth != AuthKind.Password;
        bool configured = supportsOAuth && OAuthService.IsConfigured(p.OAuth);
        _oauthButton.Visibility = supportsOAuth ? Visibility.Visible : Visibility.Collapsed;
        _oauthButton.IsEnabled = configured;
        _oauthButton.Content = p.OAuth == AuthKind.OAuthGoogle ? L.T("Iniciar sesión con Google") : L.T("Iniciar sesión con Microsoft");
        _oauthStatus.Text = supportsOAuth && !configured
            ? L.T("Para iniciar sesión con OAuth, añade el Client ID en Configuración › Cuentas › OAuth (ver README).")
              + (p.OAuth == AuthKind.OAuthGoogle ? L.T(" Mientras tanto puedes usar una contraseña de aplicación.") : "")
            : "";
        _oauthStatus.Visibility = string.IsNullOrEmpty(_oauthStatus.Text) ? Visibility.Collapsed : Visibility.Visible;
        _passwordSection.Visibility = p.OAuth == AuthKind.OAuthMicrosoft && configured ? Visibility.Collapsed : Visibility.Visible;

        _imapHost.Text = p.ImapHost; _imapPort.Value = p.ImapPort; _imapSec.SelectedIndex = (int)p.ImapSec;
        _smtpHost.Text = p.SmtpHost; _smtpPort.Value = p.SmtpPort; _smtpSec.SelectedIndex = (int)p.SmtpSec;
        _serverExpander.IsExpanded = p.Id is "other" or "exchange";

        // Claro: solo usuario y contraseña; lo demás ya va puesto (los servidores asoman si falla la conexión).
        bool simple = p.Id == "claro";
        foreach (var e in new UIElement[] { _name, _alias, _colorLabel, _colorRow, _unified, _serverExpander })
            e.Visibility = simple ? Visibility.Collapsed : Visibility.Visible;
        _email.Header = simple ? L.T("Usuario") : L.T("Correo electrónico");
        _email.PlaceholderText = simple ? "usuario@claro.net.do" : "tu@dominio.com";
        _password.Header = simple ? L.T("Contraseña") : L.T("Contraseña (o contraseña de aplicación)");
        _status.IsOpen = false;
    }

    private async Task OAuthSignInAsync()
    {
        _oauthButton.IsEnabled = false;
        _oauthStatus.Visibility = Visibility.Visible;
        _oauthStatus.Text = L.T("Completa el inicio de sesión en el navegador…");
        try
        {
            _oauth = await OAuthService.SignInAsync(_preset.OAuth, string.IsNullOrWhiteSpace(_email.Text) ? null : _email.Text.Trim(), CancellationToken.None);
            _email.Text = _oauth.Email;
            if (string.IsNullOrWhiteSpace(_name.Text)) _name.Text = _oauth.Name;
            _oauthStatus.Text = L.F($"✓ Sesión iniciada como {_oauth.Email}. Pulsa Conectar.");
            _passwordSection.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            _oauthStatus.Text = L.T("No se pudo iniciar sesión: ") + ex.Message;
        }
        finally { _oauthButton.IsEnabled = true; }
    }

    private async Task AutodetectAsync()
    {
        var email = _email.Text.Trim();
        if (!email.Contains('@')) { ShowStatus(L.T("Escribe primero tu correo."), InfoBarSeverity.Warning); return; }
        if (ProviderPresets.FromEmail(email) is { } known)
        {
            _imapHost.Text = known.ImapHost; _imapPort.Value = known.ImapPort; _imapSec.SelectedIndex = (int)known.ImapSec;
            _smtpHost.Text = known.SmtpHost; _smtpPort.Value = known.SmtpPort; _smtpSec.SelectedIndex = (int)known.SmtpSec;
            ShowStatus(L.F($"Detectado: {known.Name}."), InfoBarSeverity.Success);
            return;
        }
        ShowStatus(L.T("Buscando servidores…"), InfoBarSeverity.Informational);
        var found = await ProviderPresets.GuessServersAsync(email, CancellationToken.None);
        if (found is { } f)
        {
            _imapHost.Text = f.imap; _imapPort.Value = 993; _imapSec.SelectedIndex = 0;
            _smtpHost.Text = f.smtp; _smtpPort.Value = 587; _smtpSec.SelectedIndex = 1;
            ShowStatus(L.F($"Encontrado {f.imap}. Pulsa Probar conexión para comprobarlo."), InfoBarSeverity.Success);
        }
        else ShowStatus(L.T("No se encontró el servidor. Consulta los datos IMAP/SMTP con tu proveedor."), InfoBarSeverity.Warning);
    }

    private Account BuildAccount()
    {
        var email = _email.Text.Trim();
        if (_preset.Id == "claro" && email.Length > 0 && !email.Contains('@')) email += "@claro.net.do";
        return new Account
        {
            Email = email,
            DisplayName = string.IsNullOrWhiteSpace(_name.Text) ? email.Split('@')[0] : _name.Text.Trim(),
            Alias = _alias.Text.Trim(),
            Provider = _preset.Id == "other" ? (ProviderPresets.FromEmail(email)?.Id ?? "other") : _preset.Id,
            ColorHex = _color,
            Auth = _oauth != null ? _preset.OAuth : AuthKind.Password,
            UserName = string.IsNullOrWhiteSpace(_user.Text) ? email : _user.Text.Trim(),
            ImapHost = _imapHost.Text.Trim(), ImapPort = (int)_imapPort.Value, ImapSecurity = (SecurityMode)Math.Max(0, _imapSec.SelectedIndex),
            SmtpHost = _smtpHost.Text.Trim(), SmtpPort = (int)_smtpPort.Value, SmtpSecurity = (SecurityMode)Math.Max(0, _smtpSec.SelectedIndex),
            SmtpUserName = _smtpUser.Text.Trim(),
            IncludeInUnified = _unified.IsChecked == true,
        };
    }

    private string? ValidateForm(Account a)
    {
        if (!a.Email.Contains('@')) return L.T("Escribe un correo válido.");
        if (string.IsNullOrWhiteSpace(a.ImapHost) || string.IsNullOrWhiteSpace(a.SmtpHost))
        {
            _serverExpander.IsExpanded = true;
            return L.T("Faltan los servidores IMAP/SMTP. Pulsa Autodetectar o rellénalos.");
        }
        if (_oauth == null && string.IsNullOrEmpty(_password.Password))
            return _preset.OAuth == AuthKind.OAuthMicrosoft
                ? L.T("Outlook requiere iniciar sesión con Microsoft (OAuth).")
                : L.T("Escribe la contraseña.");
        return null;
    }

    private async Task<bool> TestAsync()
    {
        var a = BuildAccount();
        if (ValidateForm(a) is { } err) { ShowStatus(err, InfoBarSeverity.Warning); return false; }
        ShowStatus(L.T("Probando conexión…"), InfoBarSeverity.Informational);
        if (_oauth != null) { a.Id = -1; OAuthService.CacheToken(-1, _oauth.AccessToken, _oauth.ExpiresUtc); }
        string? result;
        if (_preset.Id == "claro" && a.ImapHost == _preset.ImapHost && a.SmtpHost == _preset.SmtpHost)
        {
            result = await MailConnection.TestWithAlternativesAsync(a, _password.Password, ProviderPresets.ClaroAlternatives, TimeSpan.FromSeconds(15));
            _imapHost.Text = a.ImapHost; _smtpHost.Text = a.SmtpHost; _smtpPort.Value = a.SmtpPort; _smtpSec.SelectedIndex = (int)a.SmtpSecurity;
        }
        else
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            result = await MailConnection.TestAsync(a, _password.Password, cts.Token);
        }
        // Diagnóstico (sin contraseña): queda en %LocalAppData%\AuroraMail\aurora.log
        var domain = a.Email.Contains('@') ? a.Email[(a.Email.IndexOf('@') + 1)..] : "?";
        App.Trace($"Probar conexión [{_preset.Id}, dominio {domain}, auth {a.Auth}] IMAP {a.ImapHost}:{a.ImapPort}/{a.ImapSecurity} · " +
                  $"SMTP {a.SmtpHost}:{a.SmtpPort}/{a.SmtpSecurity} → {(result ?? "OK")}");
        if (result == null) { ShowStatus(L.T("Conexión correcta con IMAP y SMTP."), InfoBarSeverity.Success); return true; }
        ShowStatus(L.T("Error de conexión · ") + result, InfoBarSeverity.Error);
        _serverExpander.Visibility = Visibility.Visible;
        _serverExpander.IsExpanded = true;
        return false;
    }

    private void ShowStatus(string msg, InfoBarSeverity sev)
    {
        _status.Message = msg;
        _status.Severity = sev;
        _status.IsOpen = true;
    }

    private async void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true; // el diálogo se cierra solo si todo sale bien
        var deferral = args.GetDeferral();
        IsPrimaryButtonEnabled = false;
        try
        {
            if (!await TestAsync()) return;
            var a = BuildAccount();
            using (var db = new MailDbContext())
            {
                if (db.Accounts.Any(x => x.Email == a.Email)) { ShowStatus(L.T("Esta cuenta ya está conectada."), InfoBarSeverity.Warning); return; }
                a.SortOrder = db.Accounts.Count();
                db.Accounts.Add(a);
                await db.SaveChangesAsync();
            }
            if (_oauth != null)
            {
                if (!string.IsNullOrEmpty(_oauth.RefreshToken)) CredentialService.Save(a.Id, "refresh", _oauth.RefreshToken);
                OAuthService.CacheToken(a.Id, _oauth.AccessToken, _oauth.ExpiresUtc);
            }
            else CredentialService.Save(a.Id, "password", _password.Password);
            CreatedAccount = a;
            args.Cancel = false;
        }
        catch (Exception ex)
        {
            App.Log(ex); // detalle completo en error.log
            ShowStatus(L.T("No se pudo guardar la cuenta: ") + (ex.InnerException?.Message ?? ex.Message), InfoBarSeverity.Error);
        }
        finally
        {
            IsPrimaryButtonEnabled = true;
            deferral.Complete();
        }
    }

    /// <summary>Abre el asistente directamente en el formulario de un proveedor (desde Configuración).</summary>
    public void StartWith(ProviderPreset p) => ShowForm(p);

#if DEBUG
    internal (int Fields, Account Built) TestSimple(string user)
    {
        _email.Text = user;
        return (new UIElement[] { _name, _email, _passwordSection, _alias, _colorRow, _unified, _serverExpander }.Count(e => e.Visibility == Visibility.Visible), BuildAccount());
    }
#endif
}
