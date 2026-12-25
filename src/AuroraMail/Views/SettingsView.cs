using AuroraMail.Data;
using AuroraMail.Helpers;
using AuroraMail.Models;
using AuroraMail.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace AuroraMail.Views;

/// <summary>Página de configuración a pantalla completa con menú lateral (Cuentas, General, Notificaciones…).</summary>
public sealed partial class SettingsView : UserControl
{
    private readonly MainWindow _main;
    private ListView _menu = new();
    private StackPanel _content = new();
    private ScrollViewer _scroll = new();
    private bool _accountsChanged;
    private string _current = "accounts";

    private static readonly (string Key, string Title, string Glyph, bool Ready)[] Sections =
    {
        ("accounts", L.T("Cuentas"), "", true),
        ("general", "General", "", true),
        ("notifications", L.T("Notificaciones"), "", true),
        ("appearance", L.T("Apariencia"), "", true),
        ("signatures", L.T("Firmas"), "", true),
        ("privacy", L.T("Privacidad y seguridad"), "", true),
        ("rules", L.T("Reglas y filtros"), "", true),
        ("ai", L.T("Asistente IA"), "", true),
        ("backup", L.T("Copia de seguridad"), "", true),
        ("vpn", "VPN", "\uE705", true),
        ("contacts", L.T("Contactos"), "\uE716", true),
        ("calendar", L.T("Calendario"), "\uE787", true),
    };

    public SettingsView(MainWindow main)
    {
        _main = main;
        BuildShell();
        // Los pinceles creados en código no siguen el tema solos: se reconstruye la página al cambiarlo.
        ActualThemeChanged += (_, _) => { BuildShell(); Open(_current); };
    }

#if DEBUG
    internal bool TestFits()
    {
        var x = _content.TransformToVisual(_scroll).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
        return x >= 0 && x + _content.ActualWidth <= _scroll.ActualWidth + 1;
    }
#endif

    private void BuildShell()
    {
        _menu = new ListView { SelectionMode = ListViewSelectionMode.Single };
        _content = new StackPanel { Spacing = 16, MaxWidth = 920, HorizontalAlignment = HorizontalAlignment.Stretch };
        _scroll = new ScrollViewer { Padding = new Thickness(36, 12, 36, 36) };
        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var left = new Grid { Padding = new Thickness(10, 4, 6, 10), RowSpacing = 8 };
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var back = new Button { Style = Res<Style>("AuroraToolbarButton"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        back.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { new FontIcon { Glyph = "", FontSize = 14 }, new TextBlock { Text = L.T("Volver al correo") } } };
        back.Click += async (_, _) => await CloseAsync();
        left.Children.Add(back);
        foreach (var s in Sections)
        {
            var row = new Grid { ColumnSpacing = 12, MinHeight = 34 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new FontIcon { Glyph = s.Glyph, FontSize = 15, Foreground = Res<Brush>("AuroraTextSecondaryBrush") });
            var t = new TextBlock { Text = s.Title, VerticalAlignment = VerticalAlignment.Center, Foreground = Res<Brush>("AuroraTextBrush") };
            Grid.SetColumn(t, 1); row.Children.Add(t);
            if (!s.Ready)
            {
                var soon = new TextBlock { Text = L.T("Pronto"), FontSize = 10, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(soon, 2); row.Children.Add(soon);
            }
            _menu.Items.Add(new ListViewItem { Content = row, Tag = s.Key });
        }
        _menu.SelectionChanged += (_, _) => { if (_menu.SelectedItem is ListViewItem i) Show((string)i.Tag); };
        Grid.SetRow(_menu, 1);
        left.Children.Add(_menu);
        root.Children.Add(left);

        var panel = new Border
        {
            Background = Res<Brush>("AuroraPanelTranslucentBrush"), BorderBrush = Res<Brush>("AuroraBorderBrush"),
            BorderThickness = new Thickness(1, 1, 0, 0), CornerRadius = new CornerRadius(14, 0, 0, 0)
        };
        // Dentro de un Grid: directamente en el ScrollViewer, un panel con MaxWidth se centra según su contenido y se salía por la derecha.
        _scroll.HorizontalScrollMode = ScrollMode.Disabled;
        _scroll.Content = new Grid { Children = { _content } };
        panel.Child = _scroll;
        Grid.SetColumn(panel, 1);
        root.Children.Add(panel);
        Content = root;
    }

    private static T Res<T>(string key) => (T)ThemeService.Resource(key);

    public void Open(string? section)
    {
        _accountsChanged = false;
        var key = section ?? "accounts";
        var item = _menu.Items.OfType<ListViewItem>().FirstOrDefault(i => (string)i.Tag == key);
        if (ReferenceEquals(_menu.SelectedItem, item)) Show(key); else _menu.SelectedItem = item;
    }

    private async Task CloseAsync()
    {
        _main.CloseSettings();
        await _main.OnSettingsChanged(_accountsChanged);
    }

    private void Show(string key)
    {
        _current = key;
        _content.Children.Clear();
        _scroll.ChangeView(null, 0, null, true);
        switch (key)
        {
            case "accounts": _ = BuildAccountsAsync(); break;
            case "general": BuildGeneral(); break;
            case "notifications": _ = BuildNotificationsAsync(); break;
            case "appearance": BuildAppearance(); break;
            case "signatures": _ = BuildSignaturesAsync(); break;
            case "privacy": BuildPrivacy(); break;
            case "ai": BuildAi(); break;
            case "rules": _ = BuildRulesAsync(); break;
            case "backup": BuildBackup(); break;
            case "vpn": BuildVpn(); break;
            case "contacts": _ = BuildContactsAsync(); break;
            case "calendar": _ = BuildCalendarAsync(); break;
            default:
                var s = Sections.First(x => x.Key == key);
                Header(s.Title, L.T("Esta sección llegará en una próxima versión de Aurora Mail."));
                break;
        }
    }

    // ---------- Bloques visuales ----------

    private void Header(string title, string subtitle)
    {
        _content.Children.Add(new StackPanel
        {
            Spacing = 4, Margin = new Thickness(0, 12, 0, 4),
            Children =
            {
                new TextBlock { Text = title, FontSize = 26, FontWeight = FontWeights.SemiBold, FontFamily = Res<FontFamily>("AuroraDisplayFont"), Foreground = Res<Brush>("AuroraTextBrush") },
                new TextBlock { Text = subtitle, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = Res<Brush>("AuroraTextSecondaryBrush") }
            }
        });
    }

    private StackPanel Card(string? title = null, string? subtitle = null, UIElement? headerRight = null)
    {
        var body = new StackPanel { Spacing = 12 };
        if (title != null)
        {
            var head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var texts = new StackPanel { Spacing = 2 };
            texts.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 15, Foreground = Res<Brush>("AuroraTextBrush") });
            if (subtitle != null) texts.Children.Add(new TextBlock { Text = subtitle, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Res<Brush>("AuroraTextSecondaryBrush") });
            head.Children.Add(texts);
            if (headerRight is FrameworkElement hr) { Grid.SetColumn(hr, 1); hr.VerticalAlignment = VerticalAlignment.Center; head.Children.Add(hr); }
            body.Children.Add(head);
        }
        _content.Children.Add(new Border
        {
            Background = Res<Brush>("AuroraPanelBrush"), BorderBrush = Res<Brush>("AuroraBorderBrush"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), Padding = new Thickness(20, 18, 20, 18), Child = body
        });
        return body;
    }

    private static Grid SettingRow(string title, string? description, FrameworkElement control)
    {
        var g = new Grid { ColumnSpacing = 16 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock { Text = title, Foreground = Res<Brush>("AuroraTextBrush"), TextWrapping = TextWrapping.Wrap });
        if (description != null) texts.Children.Add(new TextBlock { Text = description, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Res<Brush>("AuroraTextSecondaryBrush") });
        g.Children.Add(texts);
        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        g.Children.Add(control);
        return g;
    }

    private static ToggleSwitch Toggle(bool value, Action<bool> onChange)
    {
        var t = new ToggleSwitch { IsOn = value, OnContent = "", OffContent = "", MinWidth = 0 };
        t.Toggled += (_, _) => { onChange(t.IsOn); SettingsService.Save(); };
        return t;
    }

    /// <summary>Selector tipo "pastilla" (Claro / Oscuro / Sistema).</summary>
    private static Border Segmented(string[] labels, int selected, Action<int> onSelect)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        var buttons = new List<ToggleButton>();
        for (int i = 0; i < labels.Length; i++)
        {
            int idx = i;
            var b = new ToggleButton { Content = labels[i], IsChecked = i == selected, CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 5, 14, 6), BorderThickness = new Thickness(0), MinWidth = 72 };
            b.Click += (_, _) => { foreach (var o in buttons) o.IsChecked = o == b; onSelect(idx); };
            buttons.Add(b);
            sp.Children.Add(b);
        }
        return new Border { Background = Res<Brush>("AuroraChipBrush"), CornerRadius = new CornerRadius(10), Padding = new Thickness(3), Child = sp };
    }

    // ---------- Cuentas ----------

    private async Task BuildAccountsAsync()
    {
        Header(L.T("Cuentas"), L.T("Conecta todas tus cuentas de correo y gestiónalas desde una sola bandeja unificada."));

        Card(L.T("Tema de la aplicación"), L.T("Elige cómo se ve Aurora Mail. \"Sistema\" sigue el tema de Windows."),
             Segmented(new[] { L.T("Claro"), L.T("Oscuro"), L.T("Sistema") },
                 SettingsService.Current.Theme switch { ThemeMode.Light => 0, ThemeMode.Dark => 1, _ => 2 },
                 i => ThemeService.SetTheme(i switch { 0 => ThemeMode.Light, 1 => ThemeMode.Dark, _ => ThemeMode.System })));

        List<Account> accounts;
        using (var db = new MailDbContext()) accounts = await db.Accounts.AsNoTracking().OrderBy(a => a.SortOrder).ToListAsync();
        var list = Card(L.F($"Cuentas conectadas ({accounts.Count})"), accounts.Count == 0 ? L.T("Aún no has conectado ninguna cuenta.") : L.T("Cada cuenta tiene su color para identificarla en toda la app."));
        foreach (var a in accounts) list.Children.Add(AccountRow(a));

        var add = Card(L.T("Agregar una cuenta"), L.T("Inicia sesión con tu proveedor o configura IMAP/SMTP manualmente."));
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        for (int i = 0; i < 3; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < ProviderPresets.All.Length; i += 3) grid.RowDefinitions.Add(new RowDefinition());
        int col = 0;
        foreach (var p in ProviderPresets.All)
        {
            var preset = p;
            var tile = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(12), CornerRadius = new CornerRadius(12), MinHeight = 86 };
            tile.Content = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new Border { HorizontalAlignment = HorizontalAlignment.Left, Width = 28, Height = 28, CornerRadius = new CornerRadius(8), Background = ThemeService.Brush(p.Color),
                        Child = new TextBlock { Text = p.Name[..1], FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } },
                    new TextBlock { Text = p.Name, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                }
            };
            tile.Click += async (_, _) =>
            {
                var dlg = new AddAccountDialog { XamlRoot = XamlRoot, RequestedTheme = ActualTheme };
                dlg.StartWith(preset);
                await dlg.ShowAsync();
                if (dlg.CreatedAccount is { } acc) { await _main.OnAccountAdded(acc); _accountsChanged = false; Show("accounts"); }
            };
            Grid.SetColumn(tile, col % 3);
            Grid.SetRow(tile, col / 3);
            col++;
            grid.Children.Add(tile);
        }
        add.Children.Add(grid);

        // OAuth
        var s = SettingsService.Current;
        var oauth = Card(L.T("Inicio de sesión OAuth (Google y Microsoft)"),
            L.T("Registra la app en Google Cloud y en Azure para obtener tus Client ID (pasos en el README). Gmail también funciona con contraseña de aplicación."));
        var gid = new TextBox { Header = "Google · Client ID", Text = s.GoogleClientId };
        var gsec = new PasswordBox { Header = L.T("Google · Client secret (app de escritorio)"), Password = s.GoogleClientSecret };
        var mid = new TextBox { Header = "Microsoft (Azure) · Application (client) ID", Text = s.MicrosoftClientId };
        var save = new Button { Content = L.T("Guardar"), Style = Res<Style>("AccentButtonStyle") };
        var saved = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Foreground = Res<Brush>("AuroraTextSecondaryBrush") };
        save.Click += (_, _) =>
        {
            s.GoogleClientId = gid.Text.Trim(); s.GoogleClientSecret = gsec.Password.Trim(); s.MicrosoftClientId = mid.Text.Trim();
            SettingsService.Save();
            saved.Text = L.T("Guardado.");
        };
        oauth.Children.Add(gid); oauth.Children.Add(gsec); oauth.Children.Add(mid);
        oauth.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { save, saved } });
    }

    private Grid AccountRow(Account a)
    {
        var g = new Grid { ColumnSpacing = 14, Padding = new Thickness(0, 6, 0, 6) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var avatar = new Grid { Width = 36, Height = 36 };
        avatar.Children.Add(new Ellipse { Fill = ThemeService.Brush(a.ColorHex) });
        avatar.Children.Add(new TextBlock { Text = a.Email[..1].ToUpperInvariant(), FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 15, 17, 21)) });
        g.Children.Add(avatar);

        var state = MailService.StateOf(a.Id);
        var err = MailService.LastError(a.Id);
        string provider = ProviderPresets.ById(a.Provider).Name;
        string auth = a.Auth == AuthKind.Password ? "IMAP" : "OAuth";
        string last = a.LastSyncUtc is { } t ? L.F($" · última sincronización {t.ToLocalTime():HH:mm}") : "";
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        texts.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(a.Alias) ? a.Email : $"{a.Alias} · {a.Email}", FontWeight = FontWeights.SemiBold, Foreground = Res<Brush>("AuroraTextBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
        texts.Children.Add(new TextBlock { Text = $"{provider} · {auth}{last}" + (state == SyncState.Offline && err != null ? $" · {err}" : ""), FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Res<Brush>("AuroraTextSecondaryBrush") });
        Grid.SetColumn(texts, 1); g.Children.Add(texts);

        var (stText, stBrush) = state switch
        {
            SyncState.Synced => (L.T("Sincronizado"), ThemeService.Brush("#81C995")),
            SyncState.Syncing => (L.T("Sincronizando…"), Res<Brush>("AuroraAccentBrush") as SolidColorBrush ?? ThemeService.Brush("#8B9CFF")),
            SyncState.Offline => (L.T("Sin conexión"), ThemeService.Brush("#F28B82")),
            _ => (L.T("Conectando…"), ThemeService.Brush("#A3A9B8"))
        };
        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center,
            Children = { new Ellipse { Width = 8, Height = 8, Fill = stBrush, VerticalAlignment = VerticalAlignment.Center }, new TextBlock { Text = stText, FontSize = 12, Foreground = stBrush } } };
        Grid.SetColumn(status, 2); g.Children.Add(status);

        var unified = new CheckBox { Content = L.T("En bandeja unificada"), IsChecked = a.IncludeInUnified, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        unified.Click += async (_, _) => { await UpdateAccountAsync(a.Id, x => x.IncludeInUnified = unified.IsChecked == true); };
        Grid.SetColumn(unified, 3); g.Children.Add(unified);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        var edit = new Button { Style = Res<Style>("AuroraIconButton"), Content = new FontIcon { Glyph = "", FontSize = 14 } };
        ToolTipService.SetToolTip(edit, L.T("Ajustes de la cuenta"));
        edit.Click += async (_, _) => await EditAccountAsync(a);
        var remove = new Button { Style = Res<Style>("AuroraIconButton"), Content = new FontIcon { Glyph = "", FontSize = 14 } };
        ToolTipService.SetToolTip(remove, L.T("Desconectar cuenta"));
        remove.Click += async (_, _) => await RemoveAccountAsync(a);
        actions.Children.Add(edit); actions.Children.Add(remove);
        Grid.SetColumn(actions, 4); g.Children.Add(actions);
        return g;
    }

    private async Task UpdateAccountAsync(int id, Action<Account> change)
    {
        using var db = new MailDbContext();
        var acc = await db.Accounts.FindAsync(id);
        if (acc == null) return;
        change(acc);
        await db.SaveChangesAsync();
        MailService.ReloadAccount(acc);
        _accountsChanged = true;
    }

    private async Task EditAccountAsync(Account a)
    {
        var alias = new TextBox { Header = "Alias", Text = a.Alias };
        var name = new TextBox { Header = L.T("Nombre del remitente"), Text = a.DisplayName };
        var notif = new ToggleSwitch { Header = L.T("Notificaciones de esta cuenta"), IsOn = a.NotificationsEnabled };
        var colors = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        string selected = a.ColorHex;
        foreach (var c in AddAccountDialog.AccountColors)
        {
            var color = c;
            var b = new Button { Width = 28, Height = 28, Padding = new Thickness(0), CornerRadius = new CornerRadius(14), Background = ThemeService.Brush(c), BorderThickness = new Thickness(c == selected ? 3 : 0), Tag = c };
            b.Click += (_, _) => { selected = color; foreach (var o in colors.Children.OfType<Button>()) o.BorderThickness = new Thickness((string)o.Tag == color ? 3 : 0); };
            colors.Children.Add(b);
        }
        var password = new PasswordBox { Header = L.T("Nueva contraseña (déjalo vacío para no cambiarla)"), Visibility = a.Auth == AuthKind.Password ? Visibility.Visible : Visibility.Collapsed };
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = a.Email, PrimaryButtonText = L.T("Guardar"), CloseButtonText = L.T("Cancelar"), DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel { Spacing = 12, Width = 420, Children = { name, alias, new TextBlock { Text = L.T("Color") }, colors, notif, password } }
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        await UpdateAccountAsync(a.Id, x => { x.Alias = alias.Text.Trim(); x.DisplayName = name.Text.Trim(); x.ColorHex = selected; x.NotificationsEnabled = notif.IsOn; });
        if (!string.IsNullOrEmpty(password.Password))
        {
            CredentialService.Save(a.Id, "password", password.Password);
            MailService.WakeAll();
        }
        Show("accounts");
    }

    private async Task RemoveAccountAsync(Account a)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = L.F($"¿Desconectar {a.Email}?"),
            Content = L.T("Se borrarán de este equipo la cuenta, su caché de mensajes y sus credenciales. El correo en el servidor no se toca."),
            PrimaryButtonText = L.T("Desconectar"), CloseButtonText = L.T("Cancelar"), DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        await MailService.StopAsync(a.Id);
        using (var db = new MailDbContext())
        {
            await db.Messages.Where(m => m.AccountId == a.Id).ExecuteDeleteAsync();
            await db.Folders.Where(f => f.AccountId == a.Id).ExecuteDeleteAsync();
            await db.PendingActions.Where(p => p.AccountId == a.Id).ExecuteDeleteAsync();
            await db.Accounts.Where(x => x.Id == a.Id).ExecuteDeleteAsync();
        }
        CredentialService.RemoveAll(a.Id);
        _accountsChanged = true;
        await _main.OnSettingsChanged(true);
        Show("accounts");
    }

    // ---------- General ----------

    private void BuildGeneral()
    {
        var s = SettingsService.Current;
        Header("General", L.T("Comportamiento de la ventana, el inicio y el envío."));
        var c = Card(L.T("Segundo plano y bandeja del sistema"));
        c.Children.Add(SettingRow(L.T("Al cerrar la ventana, mantener en la bandeja del sistema"),
            L.T("La app sigue conectada y te avisa de cada correo nuevo. Para salir del todo: icono de la bandeja › Salir por completo."),
            Toggle(s.CloseToTray, v => s.CloseToTray = v)));
        c.Children.Add(SettingRow(L.T("Iniciar con Windows minimizado en la bandeja"), null,
            Toggle(s.StartWithWindows, v => { s.StartWithWindows = v; StartupService.Apply(v); })));
        c.Children.Add(SettingRow(L.T("Seguir sincronizando en segundo plano"), L.T("Mantiene las conexiones IMAP IDLE abiertas con la ventana oculta."),
            Toggle(s.BackgroundSync, v => s.BackgroundSync = v)));

        var send = Card(L.T("Envío"));
        var undo = new ComboBox { Width = 160 };
        int[] options = { 0, 5, 10, 20, 30 };
        foreach (var o in options) undo.Items.Add(o == 0 ? L.T("Desactivado") : L.F($"{o} segundos"));
        undo.SelectedIndex = Math.Max(0, Array.IndexOf(options, s.UndoSendSeconds));
        undo.SelectionChanged += (_, _) => { s.UndoSendSeconds = options[undo.SelectedIndex]; SettingsService.Save(); };
        send.Children.Add(SettingRow(L.T("Deshacer envío"), L.T("Tiempo durante el que puedes cancelar un correo tras pulsar Enviar."), undo));
        BuildGeneralExtras();
    }

    // ---------- Notificaciones ----------

    private async Task BuildNotificationsAsync()
    {
        var s = SettingsService.Current;
        Header(L.T("Notificaciones"), L.T("Avisos nativos de Windows por cada correo nuevo, con acciones rápidas."));
        var c = Card();
        c.Children.Add(SettingRow(L.T("Mostrar notificaciones"), null, Toggle(s.NotificationsEnabled, v => s.NotificationsEnabled = v)));
        c.Children.Add(SettingRow(L.T("Mostrar vista previa del mensaje"), L.T("Desactívalo por privacidad: solo se verá el remitente y el asunto."), Toggle(s.NotificationPreview, v => s.NotificationPreview = v)));
        c.Children.Add(SettingRow(L.T("Sonido"), L.T("Cada cuenta usa un sonido distinto."), Toggle(s.NotificationSound, v => s.NotificationSound = v)));
        c.Children.Add(SettingRow(L.T("Agrupar si llegan muchos a la vez"), L.T("Más de 3 en pocos segundos → \"5 correos nuevos en Trabajo\"."), Toggle(s.GroupNotifications, v => s.GroupNotifications = v)));
        c.Children.Add(SettingRow(L.T("Pausar notificaciones"), null, Toggle(s.NotificationsPaused, v => s.NotificationsPaused = v)));

        var quiet = Card(L.T("Horario silencioso"), L.T("Además de esto, Aurora Mail respeta el modo No molestar / Concentración de Windows."));
        ComboBox Hours(int value)
        {
            var cb = new ComboBox { Width = 110 };
            cb.Items.Add("—");
            for (int h = 0; h < 24; h++) cb.Items.Add($"{h:00}:00");
            cb.SelectedIndex = value + 1;
            return cb;
        }
        var from = Hours(s.QuietHoursStart);
        var to = Hours(s.QuietHoursEnd);
        void SaveQuiet() { s.QuietHoursStart = from.SelectedIndex - 1; s.QuietHoursEnd = to.SelectedIndex - 1; SettingsService.Save(); }
        from.SelectionChanged += (_, _) => SaveQuiet();
        to.SelectionChanged += (_, _) => SaveQuiet();
        quiet.Children.Add(SettingRow(L.T("Desde"), null, from));
        quiet.Children.Add(SettingRow(L.T("Hasta"), null, to));

        List<Account> accounts;
        using (var db = new MailDbContext()) accounts = await db.Accounts.AsNoTracking().OrderBy(a => a.SortOrder).ToListAsync();
        if (accounts.Count > 0)
        {
            var per = Card(L.T("Por cuenta"));
            foreach (var a in accounts)
            {
                var id = a.Id;
                var t = new ToggleSwitch { IsOn = a.NotificationsEnabled, OnContent = "", OffContent = "", MinWidth = 0 };
                t.Toggled += async (_, _) => await UpdateAccountAsync(id, x => x.NotificationsEnabled = t.IsOn);
                per.Children.Add(SettingRow(a.Email, null, t));
            }
        }
    }

    // ---------- Apariencia ----------

    private void BuildAppearance()
    {
        var s = SettingsService.Current;
        Header(L.T("Apariencia"), L.T("Tema, color de acento y densidad de la lista."));
        var c = Card();
        c.Children.Add(SettingRow(L.T("Tema"), null, Segmented(new[] { L.T("Claro"), L.T("Oscuro"), L.T("Sistema") },
            s.Theme switch { ThemeMode.Light => 0, ThemeMode.Dark => 1, _ => 2 },
            i => ThemeService.SetTheme(i switch { 0 => ThemeMode.Light, 1 => ThemeMode.Dark, _ => ThemeMode.System }))));

        var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var hex in new[] { "#8B9CFF", "#5B8DEF", "#4FC3F7", "#4DB6AC", "#81C995", "#FDD663", "#FCAD70", "#F28B82", "#FF8BCB", "#C58AF9" })
        {
            var color = hex;
            var b = new Button { Width = 28, Height = 28, Padding = new Thickness(0), CornerRadius = new CornerRadius(14), Background = ThemeService.Brush(hex), BorderThickness = new Thickness(hex == s.AccentHex ? 3 : 0), Tag = hex };
            b.Click += (_, _) =>
            {
                s.AccentHex = color; SettingsService.Save();
                ThemeService.ApplyAccent(color);
                foreach (var o in swatches.Children.OfType<Button>()) o.BorderThickness = new Thickness((string)o.Tag == color ? 3 : 0);
            };
            swatches.Children.Add(b);
        }
        c.Children.Add(SettingRow(L.T("Color de acento"), null, swatches));
        c.Children.Add(SettingRow(L.T("Densidad de la lista"), null, Segmented(new[] { L.T("Cómoda"), L.T("Compacta") }, (int)s.Density, i =>
        {
            s.Density = (ListDensity)i; SettingsService.Save();
        })));
    }

    // ---------- Firmas ----------

    private async Task BuildSignaturesAsync()
    {
        Header(L.T("Firmas"), L.T("Configura tu firma simple y tu firma profesional. Al redactar eliges cuál usar en cada mensaje (por defecto, ninguna)."));
        List<Account> accounts;
        using (var db = new MailDbContext()) accounts = await db.Accounts.AsNoTracking().OrderBy(a => a.SortOrder).ToListAsync();
        if (accounts.Count == 0) { Card(L.T("Sin cuentas"), L.T("Agrega una cuenta para configurar su firma.")); return; }
        foreach (var a in accounts) BuildSignatureCard(a);
    }

    private void BuildSignatureCard(Account account)
    {
        var acc = account; // copia local que se actualiza con cada cambio
        var card = Card(acc.Email);
        var secondary = Res<Brush>("AuroraTextSecondaryBrush");

        // --- Estilo: Simple (texto libre) o Profesional (plantilla como una tarjeta de empresa) ---
        bool pro = acc.SignatureStyle == "pro";
        var styleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        styleRow.Children.Add(new TextBlock { Text = L.T("Editar"), VerticalAlignment = VerticalAlignment.Center, Foreground = secondary });
        card.Children.Add(styleRow);

        var box = new TextBox
        {
            Header = L.T("Texto de la firma"), Text = acc.Signature ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 90, PlaceholderText = L.T("Nombre\nCargo · Empresa\nTeléfono")
        };
        card.Children.Add(box);

        var t = SignatureHelper.Template(acc) ?? new SignatureTemplate { NamePart1 = acc.DisplayName, EmailPrimary = acc.Email };
        var proPanel = new StackPanel { Spacing = 10 };
        TextBox Field(string header, string value, string placeholder = "")
        {
            var tb = new TextBox { Header = header, Text = value, PlaceholderText = placeholder };
            return tb;
        }
        (Grid row, TextBox text, TextBox color) NameField(string header, string value, string color)
        {
            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            var tb = Field(header, value);
            var cb = Field(L.T("Color"), color, "#RRGGBB");
            Grid.SetColumn(cb, 1);
            g.Children.Add(tb); g.Children.Add(cb);
            return (g, tb, cb);
        }
        var (n1Row, name1, color1) = NameField(L.T("Nombre de la empresa (parte 1)"), t.NamePart1, t.NamePart1Color);
        var (n2Row, name2, color2) = NameField(L.T("Nombre de la empresa (parte 2, otro color)"), t.NamePart2, t.NamePart2Color);
        var (subRow, subtitle, accent) = NameField(L.T("Subtítulo (cargo o lema)"), t.Subtitle, t.AccentColor);
        accent.Header = L.T("Color de líneas");
        var phone = Field(L.T("📞 Teléfono"), t.Phone, "(829)-000-0000");
        var whatsapp = Field("📱 WhatsApp", t.WhatsApp, "(829)-000-0000");
        var email1 = Field(L.T("✉️ Correo oficial"), t.EmailPrimary, "info@empresa.com");
        var email2 = Field(L.T("✉️ Correo secundario"), t.EmailSecondary);
        var address = Field(L.T("📍 Dirección"), t.Address);
        var web = Field("🌐 Web", t.Website, "https://empresa.com");
        foreach (var el in new FrameworkElement[] { n1Row, n2Row, subRow, phone, whatsapp, email1, email2, address, web }) proPanel.Children.Add(el);
        card.Children.Add(proPanel);

        SignatureTemplate ReadTemplate() => new()
        {
            NamePart1 = name1.Text, NamePart1Color = color1.Text, NamePart2 = name2.Text, NamePart2Color = color2.Text,
            Subtitle = subtitle.Text, AccentColor = accent.Text, Phone = phone.Text, WhatsApp = whatsapp.Text,
            EmailPrimary = email1.Text, EmailSecondary = email2.Text, Address = address.Text, Website = web.Text
        };

        // --- Logo ---
        card.Children.Add(new TextBlock { Text = "Logo", Margin = new Thickness(0, 4, 0, 0), Foreground = Res<Brush>("AuroraTextBrush") });
        var logoRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var load = new Button();
        var remove = new Button { Content = L.T("Quitar logo") };
        var sizeIndex = Math.Max(0, Array.FindIndex(SignatureHelper.Sizes, s => s.Width == acc.SignatureLogoWidth));
        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Foreground = secondary, TextWrapping = TextWrapping.Wrap };
        logoRow.Children.Add(load);
        logoRow.Children.Add(remove);
        card.Children.Add(logoRow);
        var sizeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var sizeLabel = new TextBlock { Text = L.T("Tamaño"), VerticalAlignment = VerticalAlignment.Center, Foreground = secondary };
        sizeRow.Children.Add(sizeLabel);
        card.Children.Add(sizeRow);
        card.Children.Add(new TextBlock
        {
            Text = L.T("PNG, JPG, GIF o BMP. Se ajusta automáticamente a tamaño de firma (máx. 80 px de alto) y se envía incrustado en el correo."),
            FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = secondary
        });

        // --- Vista previa ---
        var previewLabel = new TextBlock { Text = L.T("Vista previa"), Margin = new Thickness(0, 4, 0, 0), Foreground = Res<Brush>("AuroraTextBrush") };
        card.Children.Add(previewLabel);
        // La vista previa usa el mismo HTML que se envía, mostrado sobre blanco (como lo verá el destinatario).
        var previewWeb = new Microsoft.UI.Xaml.Controls.WebView2 { Height = 120, DefaultBackgroundColor = Microsoft.UI.Colors.White };
        var preview = new Border
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.White), CornerRadius = new CornerRadius(10),
            BorderBrush = Res<Brush>("AuroraBorderBrush"), BorderThickness = new Thickness(1), Padding = new Thickness(6),
            Child = previewWeb
        };
        card.Children.Add(preview);

        var save = new Button { Content = L.T("Guardar firma"), Style = Res<Style>("AccentButtonStyle") };
        card.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { save, status } });

        // Cuenta "en borrador" con lo que hay ahora en el formulario (para la vista previa).
        Account Draft() => new()
        {
            Id = acc.Id, Email = acc.Email, DisplayName = acc.DisplayName,
            Signature = box.Text, SignatureLogoPath = acc.SignatureLogoPath, SignatureLogoWidth = acc.SignatureLogoWidth,
            SignatureStyle = pro ? "pro" : "simple",
            SignatureTemplateJson = System.Text.Json.JsonSerializer.Serialize(ReadTemplate())
        };

        void Refresh()
        {
            bool hasLogo = SignatureHelper.HasLogo(acc);
            load.Content = hasLogo ? L.T("Cambiar logo…") : L.T("Cargar logo…");
            remove.Visibility = hasLogo ? Visibility.Visible : Visibility.Collapsed;
            sizeRow.Visibility = hasLogo ? Visibility.Visible : Visibility.Collapsed;
            box.Visibility = pro ? Visibility.Collapsed : Visibility.Visible;
            proPanel.Visibility = pro ? Visibility.Visible : Visibility.Collapsed;

            var html = SignatureHelper.Html(Draft());
            preview.Visibility = previewLabel.Visibility = html.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (html.Length == 0) return;
            int lines = pro ? 3 + new[] { phone, whatsapp, email1, email2, address, web }.Count(f => !string.IsNullOrWhiteSpace(f.Text))
                            : 2 + SignatureHelper.NormalizeLines(box.Text).Split('\n').Length;
            int logoH = hasLogo ? SignatureHelper.DisplaySize(acc.SignatureLogoPath!, acc.SignatureLogoWidth).Height + 30 : 0;
            previewWeb.Height = Math.Clamp(lines * 23 + logoH + 40, 90, 560);
            ShowPreview("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><style>body{margin:8px 12px;background:#fff;color:#151821;" +
                        "font-family:'Segoe UI',Arial,sans-serif;font-size:14px;overflow:hidden}</style></head><body>" + html + "</body></html>");
        }

        // El WebView2 debe inicializarse antes de navegar; mientras tanto se guarda el último HTML.
        string? pendingHtml = null;
        bool webReady = false, webInit = false;
        async void ShowPreview(string page)
        {
            pendingHtml = page;
            if (!webReady)
            {
                if (webInit) return;
                webInit = true;
                try { await previewWeb.EnsureCoreWebView2Async(); webReady = true; }
                catch (Exception ex) { status.Text = L.T("No se pudo mostrar la vista previa: ") + ex.Message; return; }
            }
            previewWeb.NavigateToString(pendingHtml!);
        }

        styleRow.Children.Add(Segmented(new[] { "Simple", L.T("Profesional") }, pro ? 1 : 0, i => { pro = i == 1; status.Text = ""; Refresh(); }));
        foreach (var tb in new[] { name1, color1, name2, color2, subtitle, accent, phone, whatsapp, email1, email2, address, web })
            tb.TextChanged += (_, _) => { status.Text = ""; Refresh(); };

        sizeRow.Children.Add(Segmented(SignatureHelper.Sizes.Select(s => s.Label).ToArray(), sizeIndex, async i =>
        {
            var width = SignatureHelper.Sizes[i].Width;
            await UpdateAccountAsync(acc.Id, x => x.SignatureLogoWidth = width);
            acc.SignatureLogoWidth = width;
            Refresh();
        }));

        load.Click += async (_, _) =>
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker { ViewMode = Windows.Storage.Pickers.PickerViewMode.Thumbnail };
            foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".gif", ".bmp" }) picker.FileTypeFilter.Add(ext);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _main.Hwnd);
            Windows.Storage.StorageFile? file;
            load.IsEnabled = false; // un segundo selector abierto a la vez da error de Windows
            try { file = await picker.PickSingleFileAsync(); }
            catch (Exception ex) { status.Text = L.T("No se pudo abrir el selector de archivos: ") + ex.Message; return; }
            finally { load.IsEnabled = true; }
            if (file == null) return;
            try
            {
                var saved = SignatureHelper.SaveLogo(acc.Id, file.Path); // también borra el logo anterior
                await UpdateAccountAsync(acc.Id, x => x.SignatureLogoPath = saved);
                acc.SignatureLogoPath = saved;
                status.Text = L.T("Logo guardado.");
                Refresh();
            }
            catch (Exception ex) { status.Text = L.T("No se pudo usar esa imagen: ") + ex.Message; }
        };
        remove.Click += async (_, _) =>
        {
            SignatureHelper.DeleteLogo(acc.SignatureLogoPath);
            await UpdateAccountAsync(acc.Id, x => x.SignatureLogoPath = null);
            acc.SignatureLogoPath = null;
            status.Text = L.T("Logo quitado.");
            Refresh();
        };
        box.TextChanged += (_, _) => { status.Text = ""; Refresh(); };
        save.Click += async (_, _) =>
        {
            var d = Draft();
            await UpdateAccountAsync(acc.Id, x =>
            {
                x.Signature = d.Signature; x.SignatureStyle = d.SignatureStyle; x.SignatureTemplateJson = d.SignatureTemplateJson;
            });
            acc.Signature = d.Signature; acc.SignatureStyle = d.SignatureStyle; acc.SignatureTemplateJson = d.SignatureTemplateJson;
            status.Text = L.T("Firma guardada.");
        };
        Refresh();
    }

    // ---------- Asistente IA ----------

    private void BuildAi()
    {
        var s = SettingsService.Current;
        Header(L.T("Asistente IA"), L.T("Redacta correos, mejora tu texto, resume mensajes y sugiere respuestas con el modelo que elijas."));

        var c = Card();
        c.Children.Add(SettingRow(L.T("Activar el asistente IA"), L.T("Añade el botón «Asistente IA» al redactar y en el panel de lectura."),
            Toggle(s.AiEnabled, v => s.AiEnabled = v)));

        var prov = Card(L.T("Proveedor del modelo"), L.T("Groq, Gemini, OpenAI, Anthropic, OpenRouter… o modelos locales con LM Studio / Ollama."));
        var providerBox = new ComboBox { Header = L.T("Proveedor"), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var p in AiService.Providers) providerBox.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p.Id });
        var hint = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Res<Brush>("AuroraTextSecondaryBrush") };
        var url = new TextBox { Header = L.T("URL base de la API (compatible con OpenAI)"), Text = s.AiBaseUrl };
        var key = new PasswordBox { Header = L.T("Clave API"), PlaceholderText = L.T("Se guarda cifrada en el Administrador de credenciales de Windows") };
        var model = new ComboBox { Header = L.T("Modelo"), IsEditable = true, HorizontalAlignment = HorizontalAlignment.Stretch, Text = s.AiModel };
        if (!string.IsNullOrEmpty(s.AiModel)) { model.Items.Add(s.AiModel); model.SelectedIndex = 0; }
        var loadModels = new Button { Content = L.T("Cargar modelos"), VerticalAlignment = VerticalAlignment.Bottom };
        var modelRow = new Grid { ColumnSpacing = 8 };
        modelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        modelRow.Children.Add(model);
        Grid.SetColumn(loadModels, 1); modelRow.Children.Add(loadModels);
        var extra = new TextBox
        {
            Header = L.T("Instrucciones personales (opcional)"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64,
            Text = s.AiExtraInstructions, PlaceholderText = L.T("Ej.: Tutea siempre. Firma como «Trini». Evita frases largas.")
        };
        var status = new InfoBar { IsClosable = true, IsOpen = false };
        var save = new Button { Content = L.T("Guardar"), Style = Res<Style>("AccentButtonStyle") };
        var test = new Button { Content = L.T("Probar conexión") };

        string ProviderId() => (string)((ComboBoxItem)providerBox.SelectedItem).Tag;
        void ShowStatus(string msg, InfoBarSeverity sev) { status.Message = msg; status.Severity = sev; status.IsOpen = true; }
        string ModelText() => (model.Text ?? model.SelectedItem as string ?? "").Trim();

        bool loading = true;
        providerBox.SelectionChanged += (_, _) =>
        {
            var p = AiService.Provider(ProviderId());
            hint.Text = p.Hint;
            key.Visibility = p.NeedsKey || p.Id == "custom" ? Visibility.Visible : Visibility.Collapsed;
            key.Password = AiService.GetKey(p.Id) ?? "";
            if (loading) return;
            url.Text = p.BaseUrl;
            model.Items.Clear();
            model.Text = p.DefaultModel;
            if (!string.IsNullOrEmpty(p.DefaultModel)) { model.Items.Add(p.DefaultModel); model.SelectedIndex = 0; }
            status.IsOpen = false;
        };
        providerBox.SelectedItem = providerBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == s.AiProvider) ?? providerBox.Items[0];
        loading = false;

        void Persist()
        {
            s.AiProvider = ProviderId();
            s.AiBaseUrl = url.Text.Trim();
            s.AiModel = ModelText();
            s.AiExtraInstructions = extra.Text.Trim();
            AiService.SetKey(s.AiProvider, key.Password);
            SettingsService.Save();
        }

        save.Click += (_, _) => { Persist(); ShowStatus(L.T("Configuración del asistente guardada."), InfoBarSeverity.Success); };
        loadModels.Click += async (_, _) =>
        {
            Persist();
            loadModels.IsEnabled = false;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var list = await AiService.ListModelsAsync(s.AiProvider, s.AiBaseUrl, cts.Token);
                var current = ModelText();
                model.Items.Clear();
                foreach (var m in list) model.Items.Add(m);
                if (list.Contains(current)) model.SelectedItem = current;
                else if (list.Count > 0 && string.IsNullOrEmpty(current)) model.SelectedIndex = 0;
                ShowStatus(L.F($"{list.Count} modelos disponibles."), InfoBarSeverity.Success);
            }
            catch (Exception ex) { ShowStatus(L.T("No se pudo obtener la lista de modelos: ") + ex.Message, InfoBarSeverity.Error); }
            finally { loadModels.IsEnabled = true; }
        };
        test.Click += async (_, _) =>
        {
            Persist();
            test.IsEnabled = false;
            ShowStatus(L.T("Probando…"), InfoBarSeverity.Informational);
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var reply = await AiService.ChatAsync("Responde en una sola frase corta.", L.T("Saluda en español y di qué modelo eres."), cts.Token);
                ShowStatus(L.T("Funciona ✓  ") + (reply.Length > 160 ? reply[..160] + "…" : reply), InfoBarSeverity.Success);
            }
            catch (Exception ex) { ShowStatus("Error: " + ex.Message, InfoBarSeverity.Error); }
            finally { test.IsEnabled = true; }
        };

        prov.Children.Add(providerBox);
        prov.Children.Add(hint);
        prov.Children.Add(url);
        prov.Children.Add(key);
        prov.Children.Add(modelRow);
        prov.Children.Add(extra);
        prov.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { save, test } });
        prov.Children.Add(status);

        Card(L.T("Privacidad"),
            L.T("Al usar el asistente, el texto del correo se envía al proveedor elegido. Con LM Studio u Ollama el modelo se ejecuta en tu PC y nada sale del equipo."));
    }

    // ---------- Privacidad ----------

    private void BuildPrivacy()
    {
        var s = SettingsService.Current;
        Header(L.T("Privacidad y seguridad"), L.T("Las contraseñas y tokens se guardan en el Administrador de credenciales de Windows, nunca en texto plano."));
        var c = Card();
        c.Children.Add(SettingRow(L.T("Bloquear imágenes remotas"), L.T("Evita que los remitentes sepan cuándo abres un correo. Puedes mostrarlas mensaje a mensaje."),
            Toggle(s.BlockRemoteImages, v => s.BlockRemoteImages = v)));
        var clear = new Button { Content = L.T("Vaciar caché") };
        clear.Click += async (_, _) =>
        {
            using (var db = new MailDbContext())
            {
                await db.Messages.ExecuteDeleteAsync();
                await db.Folders.ExecuteUpdateAsync(f => f.SetProperty(x => x.HighestUid, 0u).SetProperty(x => x.UidValidity, 0u));
            }
            MailService.WakeAll();
            _accountsChanged = true;
            clear.Content = L.T("Caché vaciada · resincronizando");
        };
        c.Children.Add(SettingRow(L.T("Caché local de mensajes"), L.T("Borra los mensajes guardados en este equipo y los vuelve a descargar."), clear));
        var folder = new Button { Content = L.T("Abrir carpeta de datos") };
        folder.Click += (_, _) => _ = Windows.System.Launcher.LaunchFolderPathAsync(AppPaths.DataDir);
        c.Children.Add(SettingRow(L.T("Datos de la aplicación"), AppPaths.DataDir, folder));
    }
}
