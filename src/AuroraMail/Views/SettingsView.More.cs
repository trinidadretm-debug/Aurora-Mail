using AuroraMail.Data;
using AuroraMail.Helpers;
using AuroraMail.Models;
using AuroraMail.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace AuroraMail.Views;

/// <summary>Reglas, copia de seguridad, VPN, contactos, calendario y actualizaciones.</summary>
public sealed partial class SettingsView
{
    private ContentDialog Ask(string title, object? content, string primary) => new()
    {
        XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = title, Content = content, PrimaryButtonText = primary,
        CloseButtonText = L.T("Cancelar"), DefaultButton = ContentDialogButton.Primary
    };

    private async Task<bool> ConfirmAsync(string title, string? text, string yes)
    {
        var d = Ask(title, text, yes);
        d.DefaultButton = ContentDialogButton.Close;
        return await d.ShowAsync() == ContentDialogResult.Primary;
    }

    private static Button Btn(string text, Func<Task> click, bool accent = false)
    {
        var b = new Button { Content = text };
        if (accent) b.Style = Res<Style>("AccentButtonStyle");
        b.Click += async (_, _) =>
        {
            b.IsEnabled = false;
            try { await click(); }
            catch (Exception ex) { App.Log(ex); App.Main?.ShowToast(ex.Message, InfoBarSeverity.Error); }
            finally { b.IsEnabled = true; }
        };
        return b;
    }

    private static StackPanel Row(params UIElement[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var i in items) p.Children.Add(i);
        return p;
    }

    private static TextBlock Note(string text) =>
        new() { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = Res<Brush>("AuroraTextSecondaryBrush") };

    // ---------- General: lectura y actualizaciones ----------

    private void BuildGeneralExtras()
    {
        var s = SettingsService.Current;
        var lang = new ComboBox { Width = 160 };
        lang.Items.Add("Español"); lang.Items.Add("English");
        lang.SelectedIndex = L.English ? 1 : 0;
        lang.SelectionChanged += (_, _) =>
        {
            s.Language = lang.SelectedIndex == 1 ? "en" : "es";
            SettingsService.Save();
            App.RestartOnExit = true;
            App.ExitApp();
        };
        Card().Children.Add(SettingRow(L.T("Idioma"), L.T("Aurora Mail se reiniciará para aplicarlo."), lang));

        var read = Card(L.T("Lista de mensajes"));
        read.Children.Add(SettingRow(L.T("Agrupar por conversación"), L.T("Los mensajes de un mismo hilo se muestran en una sola fila."), Toggle(s.Conversations, v => s.Conversations = v)));
        read.Children.Add(SettingRow(L.T("Pestañas Principal, Social y Promociones"), L.T("Aparecen en Recibidos. La pestaña «Todo» muestra siempre todos los correos."), Toggle(s.CategoryTabs, v => s.CategoryTabs = v)));
        var undo = new ComboBox { Width = 160 };
        int[] options = { 0, 4, 6, 10, 20 };
        foreach (var o in options) undo.Items.Add(o == 0 ? L.T("Desactivado") : L.F($"{o} segundos"));
        undo.SelectedIndex = Math.Max(0, Array.IndexOf(options, s.UndoActionSeconds));
        undo.SelectionChanged += (_, _) => { s.UndoActionSeconds = options[undo.SelectedIndex]; SettingsService.Save(); };
        read.Children.Add(SettingRow(L.T("Deshacer al borrar, archivar o mover"), null, undo));

        var up = Card(L.T("Actualizaciones"), L.F($"Versión instalada: {UpdateService.CurrentText}"));
        var url = new TextBox { Text = s.UpdateUrl, PlaceholderText = "https://…/version.json", Width = 320 };
        url.LostFocus += (_, _) => { s.UpdateUrl = url.Text.Trim(); SettingsService.Save(); };
        up.Children.Add(SettingRow(L.T("Dirección del archivo de versiones"), L.T("La facilita quien publica la app. Vacía: no se buscan actualizaciones."), url));
        up.Children.Add(Row(Btn(L.T("Buscar actualizaciones"), async () =>
        {
            s.UpdateUrl = url.Text.Trim(); SettingsService.Save();
            if (s.UpdateUrl.Length == 0) { App.Main?.ShowToast(L.T("Falta la dirección del archivo de versiones."), InfoBarSeverity.Warning); return; }
            var info = await UpdateService.CheckAsync();
            if (info == null) { App.Main?.ShowToast(L.T("Ya tienes la última versión."), InfoBarSeverity.Success); return; }
            if (await ConfirmAsync(L.F($"Hay una versión nueva: {info.Version}"), info.Notes, L.T("Descargar e instalar"))) await UpdateService.InstallAsync(info);
        })));
    }

    // ---------- Reglas ----------

    private async Task BuildRulesAsync()
    {
        Header(L.T("Reglas y filtros"), L.T("Se aplican a los correos nuevos que llegan a Recibidos mientras Aurora Mail está abierta."));
        List<MailRule> rules;
        using (var db = new MailDbContext()) rules = await db.Rules.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
        var c = Card(null);
        if (rules.Count == 0) c.Children.Add(Note(L.T("Aún no hay reglas.")));
        foreach (var r in rules)
        {
            var on = new ToggleSwitch { IsOn = r.Enabled, OnContent = "", OffContent = "", MinWidth = 0 };
            on.Toggled += async (_, _) =>
            {
                using var db = new MailDbContext();
                await db.Rules.Where(x => x.Id == r.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.Enabled, on.IsOn));
            };
            c.Children.Add(SettingRow(string.IsNullOrWhiteSpace(r.Name) ? L.T("Regla") : r.Name, Describe(r), Row(on,
                Btn(L.T("Editar"), () => EditRuleAsync(r)),
                Btn(L.T("Eliminar"), async () =>
                {
                    if (!await ConfirmAsync(L.T("¿Eliminar esta regla?"), Describe(r), L.T("Eliminar"))) return;
                    using (var db = new MailDbContext()) await db.Rules.Where(x => x.Id == r.Id).ExecuteDeleteAsync();
                    Show("rules");
                }))));
        }
        c.Children.Add(Row(Btn(L.T("Nueva regla"), () => EditRuleAsync(new MailRule()), accent: true)));
    }

    private static string[] ActionNames => new[] { L.T("Mover a una carpeta"), L.T("Marcar como leído"), L.T("Destacar"), L.T("Enviar a la Papelera"), L.T("Poner etiqueta") };

    private static string Describe(MailRule r)
    {
        var when = new List<string>();
        if (r.FromContains.Length > 0) when.Add(L.F($"remitente contiene «{r.FromContains}»"));
        if (r.SubjectContains.Length > 0) when.Add(L.F($"asunto contiene «{r.SubjectContains}»"));
        if (r.OnlyWithAttachments) when.Add(L.T("lleva adjuntos"));
        return L.F($"Si {string.Join(L.T(" y "), when)} → {ActionNames[(int)r.Action]}{(r.Argument.Length > 0 ? $": {r.Argument}" : "")}");
    }

    public async Task EditRuleAsync(MailRule rule)
    {
        List<Account> accounts; List<MailFolder> folders;
        using (var db = new MailDbContext())
        {
            accounts = await db.Accounts.AsNoTracking().OrderBy(a => a.SortOrder).ToListAsync();
            folders = await db.Folders.AsNoTracking().ToListAsync();
        }
        var name = new TextBox { Header = L.T("Nombre"), Text = rule.Name };
        var account = new ComboBox { Header = L.T("Cuenta"), HorizontalAlignment = HorizontalAlignment.Stretch };
        account.Items.Add(new ComboBoxItem { Content = L.T("Todas las cuentas"), Tag = 0 });
        foreach (var a in accounts) account.Items.Add(new ComboBoxItem { Content = a.Email, Tag = a.Id });
        account.SelectedIndex = Math.Max(0, accounts.FindIndex(a => a.Id == rule.AccountId) + 1);
        var from = new TextBox { Header = L.T("El remitente contiene (separa varios con comas)"), Text = rule.FromContains };
        var subject = new TextBox { Header = L.T("El asunto contiene (separa varios con comas)"), Text = rule.SubjectContains };
        var attach = new CheckBox { Content = L.T("Solo si lleva adjuntos"), IsChecked = rule.OnlyWithAttachments };
        var action = new ComboBox { Header = L.T("Acción"), HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var n in ActionNames) action.Items.Add(n);
        var arg = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Res<Brush>("AuroraDangerBrush") };
        void FillArg()
        {
            arg.Items.Clear();
            var act = (RuleAction)action.SelectedIndex;
            arg.Visibility = act is RuleAction.Move or RuleAction.Tag ? Visibility.Visible : Visibility.Collapsed;
            arg.Header = act == RuleAction.Tag ? L.T("Etiqueta") : L.T("Carpeta");
            int acc = (int)((ComboBoxItem)account.SelectedItem).Tag;
            if (act == RuleAction.Tag) foreach (var t in MetaService.Tags) arg.Items.Add(new ComboBoxItem { Content = L.T(t.Name), Tag = t.Name });
            else foreach (var f in folders.Where(f => (acc == 0 || f.AccountId == acc) && f.Kind != FolderKind.Inbox).DistinctBy(f => f.FullName).OrderBy(f => f.Title))
                arg.Items.Add(new ComboBoxItem { Content = f.Title, Tag = f.FullName });
            arg.SelectedItem = arg.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == rule.Argument);
        }
        action.SelectedIndex = (int)rule.Action;
        FillArg();
        action.SelectionChanged += (_, _) => FillArg();
        account.SelectionChanged += (_, _) => FillArg();
        var dlg = Ask(rule.Id == 0 ? L.T("Nueva regla") : L.T("Editar regla"),
            new ScrollViewer { MaxHeight = 480, Content = new StackPanel { Spacing = 12, Width = 420, Children = { name, account, from, subject, attach, action, arg, error } } }, L.T("Guardar"));
        dlg.PrimaryButtonClick += (_, e) =>
        {
            if (from.Text.Trim().Length == 0 && subject.Text.Trim().Length == 0 && attach.IsChecked != true) { error.Text = L.T("Pon al menos una condición."); e.Cancel = true; }
            else if (arg.Visibility == Visibility.Visible && arg.SelectedItem == null) { error.Text = L.T("Elige la carpeta o la etiqueta."); e.Cancel = true; }
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        rule.Name = name.Text.Trim(); rule.AccountId = (int)((ComboBoxItem)account.SelectedItem).Tag;
        rule.FromContains = from.Text.Trim(); rule.SubjectContains = subject.Text.Trim(); rule.OnlyWithAttachments = attach.IsChecked == true;
        rule.Action = (RuleAction)action.SelectedIndex;
        rule.Argument = arg.Visibility == Visibility.Visible ? (string)((ComboBoxItem)arg.SelectedItem!).Tag : "";
        using (var db = new MailDbContext()) { db.Rules.Update(rule); await db.SaveChangesAsync(); }
        Show("rules");
    }

    // ---------- Copia de seguridad ----------

    private void BuildBackup()
    {
        Header(L.T("Copia de seguridad"), L.T("Un solo archivo con tus cuentas, ajustes, firmas, reglas, contactos, calendario y los correos guardados en este equipo."));
        var c = Card();
        c.Children.Add(Note(L.T("No incluye contraseñas ni claves: en otro equipo habrá que escribirlas de nuevo. El archivo contiene correos sin cifrar, así que guárdalo en un lugar seguro.")));
        c.Children.Add(SettingRow(L.T("Crear copia"), null, Btn(L.T("Guardar copia…"), async () =>
        {
            var picker = new FileSavePicker { SuggestedFileName = L.F($"AuroraMail-copia-{DateTime.Now:yyyy-MM-dd}") };
            picker.FileTypeChoices.Add(L.T("Copia de Aurora Mail"), new List<string> { ".zip" });
            InitializeWithWindow.Initialize(picker, _main.Hwnd);
            if (await picker.PickSaveFileAsync() is not { } f) return;
            await BackupService.CreateAsync(f.Path);
            App.Main?.ShowToast(L.F($"Copia guardada: {f.Name}"), InfoBarSeverity.Success);
        }, accent: true)));
        c.Children.Add(SettingRow(L.T("Restaurar copia"), L.T("Sustituye lo que hay ahora. Lo actual se aparta en la carpeta de datos, no se borra."), Btn(L.T("Restaurar…"), async () =>
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".zip");
            InitializeWithWindow.Initialize(picker, _main.Hwnd);
            if (await picker.PickSingleFileAsync() is not { } f) return;
            if (!await ConfirmAsync(L.T("¿Restaurar esta copia?"), L.F($"{f.Name}\n\nAurora Mail se cerrará y volverá a abrirse con los datos de la copia."), L.T("Restaurar"))) return;
            await BackupService.PrepareRestoreAsync(f.Path);
            App.RestartOnExit = true;
            App.ExitApp();
        })));
    }

    // ---------- VPN ----------

    private bool _vpnHooked;

    private void BuildVpn()
    {
        if (!_vpnHooked) { _vpnHooked = true; VpnService.Changed += () => DispatcherQueue.TryEnqueue(() => { if (_current == "vpn" && _main.SettingsOpen) Show("vpn"); }); }
        Header("VPN", L.T("Solo para Aurora Mail: el resto del equipo sigue con su conexión normal. Se enciende y se apaga a mano."));

        var st = Card(L.T("Estado"), VpnService.Status);
        if (VpnService.Enabled)
        {
            st.Children.Add(Note(L.T("Mientras esté encendida, el correo, las imágenes de los mensajes y el asistente IA solo salen por la VPN. Si se cae, esperan; no usan la conexión normal. Los enlaces que abras van por tu navegador, sin esta VPN.")));
            st.Children.Add(Row(Btn(L.T("Apagar la VPN"), VpnService.TurnOffAsync)));
        }

        var list = Card(L.T("Países listos"), L.T("Pulsa Conectar para salir por ese país."), Btn(L.T("Cargar archivos .conf…"), ImportVpnAsync, accent: true));
        var profiles = SettingsService.Current.VpnProfiles;
        if (profiles.Count == 0) list.Children.Add(Note(L.T("Todavía no has cargado ningún país. Más abajo se explica cómo conseguir los archivos.")));
        foreach (var p in profiles)
        {
            var country = new ComboBox { Width = 210 };
            country.Items.Add(new ComboBoxItem { Content = L.T("País sin indicar"), Tag = "" });
            foreach (var (code, n) in VpnService.Countries.OrderBy(x => x.Value)) country.Items.Add(new ComboBoxItem { Content = n, Tag = code });
            country.SelectedItem = country.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == p.Country) ?? country.Items[0];
            country.SelectionChanged += (_, _) => { p.Country = (string)((ComboBoxItem)country.SelectedItem).Tag; SettingsService.Save(); };
            bool active = VpnService.Enabled && VpnService.Selected?.Id == p.Id;
            list.Children.Add(SettingRow(VpnService.CountryName(p.Country), p.Name, Row(country,
                Btn(active ? L.T("Reconectar") : L.T("Conectar"), () => VpnService.TurnOnAsync(p)),
                Btn(L.T("Quitar"), async () => { if (await ConfirmAsync(L.F($"¿Quitar «{p.Name}»?"), L.T("Se borrará su configuración de este equipo."), L.T("Quitar"))) { await VpnService.RemoveAsync(p); Show("vpn"); } }))));
        }

        var free = Card(L.T("Países gratis con Proton VPN"), string.Join(", ", VpnService.FreeCountries.Select(VpnService.CountryName)) + L.T(". Sin límite de datos y con un dispositivo conectado a la vez."));
        free.Children.Add(Note(L.T("1. Crea una cuenta gratis en account.protonvpn.com.\n2. Entra en Downloads › WireGuard configuration, elige un servidor gratis de cada país y descarga su archivo.\n3. Vuelve aquí y pulsa «Cargar archivos .conf…». Puedes elegir varios a la vez; el país se reconoce por el nombre.")));
        free.Children.Add(Row(Btn(L.T("Abrir Proton VPN"), async () => await Windows.System.Launcher.LaunchUriAsync(new Uri("https://account.protonvpn.com/downloads")))));

        var rd = Card(L.T("República Dominicana"), L.T("Proton no la incluye en su plan gratis, y no hemos encontrado otra VPN gratuita y fiable que la tenga."));
        rd.Children.Add(Note(L.T("Opción gratis: si tienes un router o un PC encendido en RD, activa en él un servidor WireGuard (muchos routers lo traen), exporta el archivo .conf y cárgalo aquí.\n\nOpción de pago: cualquier proveedor que ofrezca RD y te deje descargar un archivo WireGuard, como Proton VPN Plus.")));
        list.Children.Add(Note(L.T("Gmail u Outlook pueden pedirte que confirmes el inicio de sesión al cambiar de país.")));
    }

    private async Task ImportVpnAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".conf");
        InitializeWithWindow.Initialize(picker, _main.Hwnd);
        var files = await picker.PickMultipleFilesAsync();
        int ok = 0;
        var errors = new List<string>();
        foreach (var f in files)
            try { VpnService.Import(f.Name, await File.ReadAllTextAsync(f.Path)); ok++; }
            catch (Exception ex) { errors.Add($"{f.Name}: {ex.Message}"); }
        if (errors.Count > 0) App.Main?.ShowToast(string.Join(" ", errors), InfoBarSeverity.Error);
        else if (ok > 0) App.Main?.ShowToast(ok == 1 ? L.T("País cargado.") : L.F($"{ok} países cargados."), InfoBarSeverity.Success);
        Show("vpn");
    }

    // ---------- Contactos ----------

    private async Task BuildContactsAsync()
    {
        Header(L.T("Contactos"), L.T("Aparecen como sugerencias al escribir en Para, CC y CCO."));
        List<Contact> all;
        using (var db = new MailDbContext()) all = await db.Contacts.AsNoTracking().ToListAsync();
        var c = Card(null);
        var search = new TextBox { PlaceholderText = L.T("Buscar contacto"), Width = 260 };
        c.Children.Add(Row(search, Btn(L.T("Nuevo contacto"), () => EditContactAsync(new Contact()), accent: true)));
        var list = new StackPanel { Spacing = 10 };
        c.Children.Add(list);
        void Fill()
        {
            list.Children.Clear();
            var q = search.Text.Trim();
            var found = all.Where(x => $"{x.Name} {x.Email} {x.Company} {x.Phone}".Contains(q, StringComparison.CurrentCultureIgnoreCase)).OrderBy(x => x.Name.Length > 0 ? x.Name : x.Email).ToList();
            if (found.Count == 0) list.Children.Add(Note(all.Count == 0 ? L.T("Aún no hay contactos.") : L.T("Sin resultados.")));
            foreach (var x in found.Take(200))
                list.Children.Add(SettingRow(x.Name.Length > 0 ? x.Name : x.Email, string.Join(" · ", new[] { x.Email, x.Phone, x.Company }.Where(t => t.Length > 0)), Row(
                    Btn(L.T("Escribir"), () => { _main.OpenCompose(new Draft { To = x.Email }); return Task.CompletedTask; }),
                    Btn(L.T("Editar"), () => EditContactAsync(x)),
                    Btn(L.T("Eliminar"), async () =>
                    {
                        if (!await ConfirmAsync(L.T("¿Eliminar este contacto?"), x.Email, L.T("Eliminar"))) return;
                        using (var db = new MailDbContext()) await db.Contacts.Where(y => y.Id == x.Id).ExecuteDeleteAsync();
                        Show("contacts");
                    }))));
        }
        search.TextChanged += (_, _) => Fill();
        Fill();
    }

    private async Task EditContactAsync(Contact x)
    {
        var name = new TextBox { Header = L.T("Nombre"), Text = x.Name };
        var email = new TextBox { Header = L.T("Correo"), Text = x.Email };
        var phone = new TextBox { Header = L.T("Teléfono"), Text = x.Phone };
        var company = new TextBox { Header = L.T("Empresa"), Text = x.Company };
        var notes = new TextBox { Header = L.T("Notas"), Text = x.Notes, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 80 };
        var error = new TextBlock { Foreground = Res<Brush>("AuroraDangerBrush") };
        var dlg = Ask(x.Id == 0 ? L.T("Nuevo contacto") : L.T("Editar contacto"), new StackPanel { Spacing = 10, Width = 380, Children = { name, email, phone, company, notes, error } }, L.T("Guardar"));
        dlg.PrimaryButtonClick += (_, e) =>
        {
            if (OutboxService.ParseRecipients(email.Text) is { Ok.Count: 1, Bad.Count: 0 }) return;
            error.Text = L.T("Escribe un correo válido.");
            e.Cancel = true;
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        (x.Name, x.Email, x.Phone, x.Company, x.Notes) = (name.Text.Trim(), email.Text.Trim(), phone.Text.Trim(), company.Text.Trim(), notes.Text.Trim());
        using (var db = new MailDbContext()) { db.Contacts.Update(x); await db.SaveChangesAsync(); }
        Show("contacts");
    }

    // ---------- Calendario ----------

    private DateTime _month = new(DateTime.Today.Year, DateTime.Today.Month, 1);

    private async Task BuildCalendarAsync()
    {
        Header(L.T("Calendario"), L.T("Eventos guardados en este equipo, con aviso. No se sincroniza con Google ni con Outlook."));
        var firstUtc = _month.AddDays(-7).ToUniversalTime();
        var lastUtc = _month.AddMonths(1).AddDays(7).ToUniversalTime();
        List<CalendarEvent> events;
        using (var db = new MailDbContext()) events = await db.Events.AsNoTracking().Where(e => e.StartUtc < lastUtc && e.EndUtc > firstUtc).ToListAsync();
        static DateTime Local(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime();

        Task Go(int months) { _month = months == 0 ? new DateTime(DateTime.Today.Year, DateTime.Today.Month, 1) : _month.AddMonths(months); Show("calendar"); return Task.CompletedTask; }
        var c = Card(_month.ToString("MMMM yyyy"), null, Row(Btn("‹", () => Go(-1)), Btn(L.T("Hoy"), () => Go(0)), Btn("›", () => Go(1)),
            Btn(L.T("Nuevo evento"), () => EditEventAsync(NewEvent(DateTime.Today)), accent: true)));

        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 4 };
        for (int i = 0; i < 7; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var start = _month.AddDays(-(((int)_month.DayOfWeek + 6) % 7)); // la semana empieza en lunes
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < 7; i++)
        {
            var h = new TextBlock { Text = start.AddDays(i).ToString("ddd"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Foreground = Res<Brush>("AuroraTextSecondaryBrush") };
            Grid.SetColumn(h, i); grid.Children.Add(h);
        }
        for (int i = 0; i < 42; i++)
        {
            var day = start.AddDays(i);
            if (i % 7 == 0) { if (day >= _month.AddMonths(1)) break; grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(92) }); }
            var cell = new StackPanel { Spacing = 2 };
            cell.Children.Add(new TextBlock { Text = day.Day.ToString(), FontSize = 12, FontWeight = day == DateTime.Today ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal, Foreground = Res<Brush>(day == DateTime.Today ? "AuroraAccentBrush" : "AuroraTextBrush") });
            var today = events.Where(e => Local(e.StartUtc) < day.AddDays(1) && Local(e.EndUtc) > day).OrderBy(e => e.StartUtc).ToList();
            foreach (var e in today.Take(3))
                cell.Children.Add(new TextBlock { Text = $"{Local(e.StartUtc):HH:mm} {e.Title}", FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1, Foreground = Res<Brush>("AuroraTextBrush") });
            if (today.Count > 3) cell.Children.Add(new TextBlock { Text = $"+{today.Count - 3}", FontSize = 11, Foreground = Res<Brush>("AuroraTextSecondaryBrush") });
            var b = new Button
            {
                Content = cell, Padding = new Thickness(6, 4, 6, 4), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(0), Opacity = day.Month == _month.Month ? 1 : 0.45,
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Top, Background = Res<Brush>(today.Count > 0 ? "AuroraAccentSoftBrush" : "AuroraChipBrush")
            };
            b.Click += async (_, _) => { if (today.Count == 0) await EditEventAsync(NewEvent(day)); else PickEvent(b, today, day); };
            Grid.SetColumn(b, i % 7); Grid.SetRow(b, i / 7 + 1);
            grid.Children.Add(b);
        }
        c.Children.Add(grid);
        c.Children.Add(Note(L.T("Para añadir una invitación recibida: abre el correo, pulsa el adjunto .ics y elige «Añadir al calendario».")));

        void PickEvent(FrameworkElement at, List<CalendarEvent> list, DateTime day)
        {
            var menu = new MenuFlyout();
            foreach (var e in list)
            {
                var i = new MenuFlyoutItem { Text = $"{Local(e.StartUtc):HH:mm} · {e.Title}" };
                i.Click += async (_, _) => await EditEventAsync(e);
                menu.Items.Add(i);
            }
            menu.Items.Add(new MenuFlyoutSeparator());
            var n = new MenuFlyoutItem { Text = L.T("Nuevo evento") };
            n.Click += async (_, _) => await EditEventAsync(NewEvent(day));
            menu.Items.Add(n);
            menu.ShowAt(at);
        }
    }

    private static CalendarEvent NewEvent(DateTime day) => new() { StartUtc = day.Date.AddHours(9).ToUniversalTime(), EndUtc = day.Date.AddHours(10).ToUniversalTime() };

    private async Task EditEventAsync(CalendarEvent e)
    {
        var s = DateTime.SpecifyKind(e.StartUtc, DateTimeKind.Utc).ToLocalTime();
        var f = DateTime.SpecifyKind(e.EndUtc, DateTimeKind.Utc).ToLocalTime();
        var title = new TextBox { Header = L.T("Título"), Text = e.Title };
        var date = new CalendarDatePicker { Header = L.T("Fecha"), Date = s, HorizontalAlignment = HorizontalAlignment.Stretch };
        var from = new TimePicker { Header = L.T("Empieza"), ClockIdentifier = "24HourClock", Time = s.TimeOfDay };
        var to = new TimePicker { Header = L.T("Termina"), ClockIdentifier = "24HourClock", Time = f.TimeOfDay };
        var place = new TextBox { Header = L.T("Lugar"), Text = e.Location };
        var notes = new TextBox { Header = L.T("Notas"), Text = e.Notes, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 80 };
        var remind = new ComboBox { Header = L.T("Aviso"), HorizontalAlignment = HorizontalAlignment.Stretch };
        int[] mins = { -1, 0, 15, 60, 1440 };
        foreach (var t in new[] { L.T("Sin aviso"), L.T("A la hora"), L.T("15 minutos antes"), L.T("1 hora antes"), L.T("1 día antes") }) remind.Items.Add(t);
        remind.SelectedIndex = Math.Max(0, Array.IndexOf(mins, e.ReminderMinutes));
        var error = new TextBlock { Foreground = Res<Brush>("AuroraDangerBrush") };
        var dlg = Ask(e.Id == 0 ? L.T("Nuevo evento") : L.T("Editar evento"), new ScrollViewer { MaxHeight = 480, Content = new StackPanel { Spacing = 10, Width = 380, Children = { title, date, from, to, place, remind, notes, error } } }, L.T("Guardar"));
        if (e.Id != 0) dlg.SecondaryButtonText = L.T("Eliminar");
        dlg.PrimaryButtonClick += (_, a) =>
        {
            if (title.Text.Trim().Length == 0 || date.Date == null) { error.Text = L.T("Pon un título y una fecha."); a.Cancel = true; }
        };
        var r = await dlg.ShowAsync();
        if (r == ContentDialogResult.None) return;
        using (var db = new MailDbContext())
        {
            if (r == ContentDialogResult.Secondary)
            {
                if (!await ConfirmAsync(L.T("¿Eliminar este evento?"), e.Title, L.T("Eliminar"))) return;
                await db.Events.Where(x => x.Id == e.Id).ExecuteDeleteAsync();
            }
            else
            {
                var day = date.Date!.Value.LocalDateTime.Date;
                var start = day + from.Time;
                var end = start.Date + (f.Date - s.Date) + to.Time; // conserva los eventos de varios días
                if (end <= start) end = end.AddDays(1);
                e.Title = title.Text.Trim(); e.StartUtc = start.ToUniversalTime(); e.EndUtc = end.ToUniversalTime();
                e.Location = place.Text.Trim(); e.Notes = notes.Text.Trim(); e.ReminderMinutes = mins[remind.SelectedIndex]; e.Notified = false;
                db.Events.Update(e);
                await db.SaveChangesAsync();
            }
        }
        Show("calendar");
    }
}
