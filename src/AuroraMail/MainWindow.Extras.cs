using AuroraMail.Data;
using AuroraMail.Helpers;
using AuroraMail.Models;
using AuroraMail.Services;
using AuroraMail.ViewModels;
using AuroraMail.Views;
using Microsoft.EntityFrameworkCore;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace AuroraMail;

/// <summary>Bandeja de salida, VPN, conversaciones, posponer, etiquetas, enlaces y adjuntos.</summary>
public sealed partial class MainWindow
{
    private ContentDialog Dialog(string title, object? content, string primary, string close = "Cancelar") => new()
    {
        XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = title, Content = content, PrimaryButtonText = primary,
        CloseButtonText = close, DefaultButton = ContentDialogButton.Close
    };

    // ---------- Enlaces ----------

    private async void FollowLink(string address)
    {
        try
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https" or "mailto")) return;
            if (u.Scheme == "mailto")
            {
                OpenCompose(new Draft { AccountId = VM.Current?.AccountId ?? 0, To = Uri.UnescapeDataString(u.AbsoluteUri[7..].Split('?')[0]) });
                return;
            }
            if (LinkSafety.Suspicious(u, VM.Current?.BodyHtml) is { } why &&
                await Dialog("Este enlace puede ser un engaño", $"{why}\n\nLleva a: {u.Host}", "Abrir igualmente").ShowAsync() != ContentDialogResult.Primary) return;
            await Windows.System.Launcher.LaunchUriAsync(u);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    // ---------- Adjuntos ----------

    private async Task<bool> ConfirmOpenAsync(string name) => !AttachmentSafety.IsDangerous(name) ||
        await Dialog($"«{name}» puede dañar tu equipo",
            "Este tipo de archivo puede ejecutar programas o abrir páginas falsas. Ábrelo solo si esperabas recibirlo y confías en quien lo envía.",
            "Abrir igualmente").ShowAsync() == ContentDialogResult.Primary;

    private async Task PreviewAttachmentAsync(MailMessage m, AttachmentItem a)
    {
        var folder = Path.Combine(AppPaths.TempDir, "vista", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, a.Name);
        ShowToast(L.F($"Abriendo «{a.Name}»…"), InfoBarSeverity.Informational);
        if (!await DownloadAttachmentAsync(m, a, path)) return;
        ToastBar.IsOpen = false;
        new PreviewWindow(path, () => _ = SaveAttachmentsToDownloadsAsync(m, new[] { a })).Activate();
    }

    private async Task AddInvitationAsync(MailMessage m, AttachmentItem a)
    {
        var path = Path.Combine(AppPaths.TempDir, Guid.NewGuid().ToString("N") + ".ics");
        Directory.CreateDirectory(AppPaths.TempDir);
        if (!await DownloadAttachmentAsync(m, a, path)) return;
        try
        {
            var events = IcsParser.Parse(await File.ReadAllTextAsync(path));
            if (events.Count == 0) { ShowToast(L.T("El archivo no contiene ningún evento."), InfoBarSeverity.Warning); return; }
            var list = string.Join("\n", events.Take(10).Select(e => $"{DateTime.SpecifyKind(e.StartUtc, DateTimeKind.Utc).ToLocalTime():ddd d MMM yyyy, HH:mm} · {e.Title}"));
            if (await Dialog("¿Añadir al calendario?", list, "Añadir").ShowAsync() != ContentDialogResult.Primary) return;
            await CalendarStore.ImportAsync(events);
            ShowToast(L.T("Añadido al calendario."), InfoBarSeverity.Success, () => OpenSettings("calendar"), L.T("Ver"));
        }
        catch (Exception ex) { App.Log(ex); ShowToast(L.T("No se pudo leer la invitación: ") + ex.Message, InfoBarSeverity.Error); }
        finally { try { File.Delete(path); } catch { } }
    }

    private async void SaveEml_Click(object sender, RoutedEventArgs e)
    {
        if (VM.Current is not { } m) return;
        var picker = new FileSavePicker { SuggestedFileName = Path.GetFileNameWithoutExtension(MailService.SafeFileName(m.Subject + ".eml")) };
        picker.FileTypeChoices.Add(L.T("Correo"), new List<string> { ".eml" });
        InitializeWithWindow.Initialize(picker, Hwnd);
        if (await picker.PickSaveFileAsync() is not { } file) return;
        try { await Task.Run(() => MailService.SaveEmlAsync(m, file.Path)); ShowToast(L.F($"Guardado: {file.Name}"), InfoBarSeverity.Success); }
        catch (Exception ex) { ShowToast(L.T("No se pudo guardar: ") + MailConnection.Friendly(ex), InfoBarSeverity.Error); }
    }

    private async void SaveContact_Click(object sender, RoutedEventArgs e)
    {
        if (VM.Current is not { } m || string.IsNullOrEmpty(m.FromAddress)) return;
        using var db = new MailDbContext();
        if (await db.Contacts.AnyAsync(c => c.Email.ToLower() == m.FromAddress.ToLower())) { ShowToast(L.T("Ya está en tus contactos."), InfoBarSeverity.Informational); return; }
        db.Contacts.Add(new Contact { Name = m.FromName, Email = m.FromAddress });
        await db.SaveChangesAsync();
        ShowToast(L.T("Contacto guardado."), InfoBarSeverity.Success, () => OpenSettings("contacts"), L.T("Ver"));
    }

    private void CreateRule_Click(object sender, RoutedEventArgs e)
    {
        if (VM.Current is not { } m) return;
        OpenSettings("rules");
        _ = _settingsView!.EditRuleAsync(new MailRule { FromContains = m.FromAddress, AccountId = m.AccountId, Name = m.FromName });
    }

    // ---------- Posponer y etiquetas ----------

    private List<MenuFlyoutItem> SnoozeItems(IList<MessageItem> items)
    {
        var list = new List<MenuFlyoutItem>();
        void Add(string text, Func<Task<DateTime?>> when, bool clear = false)
        {
            var i = new MenuFlyoutItem { Text = text };
            i.Click += async (_, _) =>
            {
                var t = await when();
                if (t == null && !clear) return;
                await VM.SnoozeAsync(items, t?.ToUniversalTime());
                ShowToast(t == null ? L.T("Vuelve a estar en Recibidos.") : L.F($"Pospuesto hasta el {t:ddd d MMM, HH:mm}"), InfoBarSeverity.Informational);
            };
            list.Add(i);
        }
        var now = DateTime.Now;
        void At(string label, DateTime t) => Add($"{label} · {t:ddd d MMM, HH:mm}", () => Task.FromResult<DateTime?>(t));
        if (VM.SelectedFolderNav?.Kind == NavKind.Snoozed) Add(L.T("Quitar de Pospuestos"), () => Task.FromResult<DateTime?>(null), clear: true);
        At(L.T("En 3 horas"), now.AddHours(3));
        At(L.T("Mañana"), now.Date.AddDays(1).AddHours(8));
        int d = ((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7;
        At(L.T("La próxima semana"), now.Date.AddDays(d == 0 ? 7 : d).AddHours(8));
        Add(L.T("Elegir fecha y hora…"), () => DateTimePrompt.AskAsync(Root, L.T("Posponer hasta")));
        return list;
    }

    private List<MenuFlyoutItem> TagItems(IList<MessageItem> items)
    {
        var list = new List<MenuFlyoutItem>();
        foreach (var (name, color) in MetaService.Tags)
        {
            var i = new MenuFlyoutItem { Text = L.T(name), Icon = new FontIcon { Glyph = "\uE91F", Foreground = ThemeService.Brush(color) } };
            i.Click += async (_, _) => await VM.SetTagAsync(items, name);
            list.Add(i);
        }
        var none = new MenuFlyoutItem { Text = L.T("Sin etiqueta") };
        none.Click += async (_, _) => await VM.SetTagAsync(items, null);
        list.Add(none);
        return list;
    }

    private void Snooze_Click(object sender, RoutedEventArgs e) => ShowMenu(SnoozeItems(SelectedMessages()), SnoozeButton);
    private void Tag_Click(object sender, RoutedEventArgs e) => ShowMenu(TagItems(SelectedMessages()), TagButton);

    private static void ShowMenu(IEnumerable<MenuFlyoutItemBase> items, FrameworkElement at)
    {
        var menu = new MenuFlyout();
        foreach (var i in items) menu.Items.Add(i);
        menu.ShowAt(at);
    }

    // ---------- Conversación ----------

    private async Task UpdateThreadAsync()
    {
        var m = VM.Current;
        if (m == null || !SettingsService.Current.Conversations) { ThreadPanel.Visibility = Visibility.Collapsed; return; }
        var all = await VM.ThreadOfAsync(m);
        if (VM.Current?.Id != m.Id) return;
        ThreadList.Children.Clear();
        ThreadPanel.Visibility = all.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var t in all)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var weight = t.Id == m.Id || !t.IsRead ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            row.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(t.FromName) ? t.FromAddress : t.FromName, FontSize = 12, FontWeight = weight, TextTrimming = TextTrimming.CharacterEllipsis });
            var preview = new TextBlock { Text = TextUtil.CleanPreview(t.Preview), FontSize = 12, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
            Grid.SetColumn(preview, 1); row.Children.Add(preview);
            var date = new TextBlock { Text = t.Date.LocalDateTime.ToString("d MMM, HH:mm"), FontSize = 11, Opacity = 0.7 };
            Grid.SetColumn(date, 2); row.Children.Add(date);
            var b = new Button
            {
                Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 3, 8, 4),
                BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(6),
                Background = t.Id == m.Id ? (Microsoft.UI.Xaml.Media.Brush)ThemeService.Resource("AuroraAccentSoftBrush") : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent)
            };
            if (t.Id != m.Id) b.Click += async (_, _) => await VM.OpenAsync(new MessageItem(t, VM.Accounts.GetValueOrDefault(t.AccountId)));
            ThreadList.Children.Add(b);
        }
    }

    private void CategoryBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (VM != null && sender.SelectedItem?.Tag is string tag) VM.Category = int.Parse(tag);
    }

    private void UpdateCategoryBar() => CategoryBar.Visibility = VM.ShowCategories ? Visibility.Visible : Visibility.Collapsed;

    private void Calendar_Click(object sender, RoutedEventArgs e) => OpenSettings("calendar");
    private void Contacts_Click(object sender, RoutedEventArgs e) => OpenSettings("contacts");

    // ---------- Bandeja de salida ----------

    private static string SubjectOf(OutboxItem i) => string.IsNullOrWhiteSpace(i.Draft.Subject) ? L.T("(sin asunto)") : i.Draft.Subject;

    private void ShowUndoBar(OutboxItem item)
    {
        void Undo()
        {
            try
            {
                if (OutboxService.TakeBack(item.Id) is { } d) OpenCompose(d);
                else ShowToast(L.T("Ya se está enviando: no se puede deshacer."), InfoBarSeverity.Warning);
            }
            catch (Exception ex) { App.Log(ex); ShowToast(ex.Message, InfoBarSeverity.Error); }
        }
        if (item.Scheduled)
        {
            ShowToast(L.F($"Se enviará el {item.DueUtc.ToLocalTime():ddd d MMM, HH:mm}"), InfoBarSeverity.Informational, Undo, L.T("Deshacer"));
            return;
        }
        int secs = SettingsService.Current.UndoSendSeconds;
        if (secs <= 0) { ShowToast(L.T("Enviando…"), InfoBarSeverity.Informational); return; }
        ShowToast(L.F($"Enviando «{SubjectOf(item)}» en {secs} s…"), InfoBarSeverity.Informational, Undo, L.T("Deshacer"), autoClose: false);
    }

    private void OnNotSent(OutboxItem i)
    {
        bool waiting = i.State == OutboxState.Waiting;
        ShowToast(waiting ? L.F($"Sin conexión: «{SubjectOf(i)}» se enviará en cuanto se pueda.") : L.F($"No se envió «{SubjectOf(i)}»: {i.LastError}"),
            waiting ? InfoBarSeverity.Warning : InfoBarSeverity.Error, () => _ = ShowOutboxAsync(), L.T("Ver"), seconds: waiting ? 6 : 30);
        if (!waiting && !AppWindow.IsVisible) NotificationService.ShowInfo(L.T("Un correo no se ha enviado"), $"{SubjectOf(i)} · {i.LastError}");
    }

    private void UpdateOutboxButton()
    {
        var all = OutboxService.Snapshot();
        bool failed = all.Any(i => i.State is OutboxState.Failed or OutboxState.Uncertain);
        OutboxButton.Visibility = all.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OutboxText.Text = failed ? L.F($"Sin enviar ({all.Count})") : L.F($"Bandeja de salida ({all.Count})");
        OutboxText.Foreground = OutboxGlyph.Foreground = (Microsoft.UI.Xaml.Media.Brush)ThemeService.Resource(failed ? "AuroraDangerBrush" : "AuroraTextBrush");
    }

    public bool SettingsOpen => SettingsHost.Visibility == Visibility.Visible;

    private async void Outbox_Click(object sender, RoutedEventArgs e) => await ShowOutboxAsync();

    private async Task ShowOutboxAsync()
    {
        ShowAndFocus();
        var panel = new StackPanel { Spacing = 14, Width = 520 };
        var dlg = Dialog(L.T("Bandeja de salida"), new ScrollViewer { Content = panel, MaxHeight = 460 }, "", L.T("Cerrar"));
        void Fill()
        {
            panel.Children.Clear();
            var all = OutboxService.Snapshot();
            if (all.Count == 0) panel.Children.Add(new TextBlock { Text = L.T("No queda nada por enviar.") });
            foreach (var i in all)
            {
                var state = i.State switch
                {
                    OutboxState.Sending => L.T("Enviando…"),
                    OutboxState.Failed => L.T("No se envió: ") + i.LastError,
                    OutboxState.Uncertain => i.LastError,
                    _ when i.Scheduled => L.F($"Programado para el {i.DueUtc.ToLocalTime():ddd d MMM, HH:mm}"),
                    _ when i.Attempts > 0 => L.F($"Esperando conexión: {i.LastError}. Próximo intento a las {i.DueUtc.ToLocalTime():HH:mm}"),
                    _ => L.T("Sale en unos segundos")
                };
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
                void Button(string text, Action action)
                {
                    var b = new Button { Content = text, IsEnabled = i.State != OutboxState.Sending };
                    b.Click += (_, _) => action();
                    buttons.Children.Add(b);
                }
                Button(i.State is OutboxState.Failed or OutboxState.Uncertain ? L.T("Reintentar") : L.T("Enviar ahora"), () => { OutboxService.SendNow(i.Id); Fill(); });
                Button(L.T("Editar"), () => { dlg.Hide(); if (OutboxService.TakeBack(i.Id) is { } d) OpenCompose(d); });
                var discard = new Button { Content = L.T("Descartar"), IsEnabled = i.State != OutboxState.Sending };
                bool armed = false;
                discard.Click += (_, _) =>
                {
                    if (!armed) { armed = true; discard.Content = L.T("¿Seguro? Se perderá"); return; }
                    OutboxService.Discard(i.Id);
                    Fill();
                };
                buttons.Children.Add(discard);
                panel.Children.Add(new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = SubjectOf(i), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = L.T("Para: ") + i.Draft.To, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = state, FontSize = 12, TextWrapping = TextWrapping.Wrap },
                        buttons
                    }
                });
            }
        }
        void OnChanged() => DispatcherQueue.TryEnqueue(Fill);
        Fill();
        OutboxService.Changed += OnChanged;
        try { await dlg.ShowAsync(); } finally { OutboxService.Changed -= OnChanged; }
    }

    // ---------- VPN ----------

    private void UpdateVpnButton()
    {
        var p = VpnService.Selected;
        VpnText.Text = VpnService.State switch
        {
            VpnState.On => "VPN · " + VpnService.CountryName(VpnService.ExitCountry is { Length: > 0 } c ? c : p?.Country ?? ""),
            VpnState.Connecting => L.T("VPN conectando…"),
            VpnState.Down => L.T("VPN caída"),
            _ => "VPN"
        };
        var brush = (Microsoft.UI.Xaml.Media.Brush)ThemeService.Resource(VpnService.State switch
        {
            VpnState.On => "AuroraAccentBrush", VpnState.Down => "AuroraDangerBrush", _ => "AuroraTextSecondaryBrush"
        });
        VpnText.Foreground = VpnGlyph.Foreground = brush;
        ToolTipService.SetToolTip(VpnButton, L.T("VPN solo para Aurora Mail: ") + VpnService.Status);
        DispatcherQueue.TryEnqueue(UpdateTitleBarRegions);
    }

    private void Vpn_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(new MenuFlyoutItem { Text = VpnService.Status, IsEnabled = false });
        if (VpnService.Enabled)
        {
            var off = new MenuFlyoutItem { Text = L.T("Apagar la VPN"), Icon = new FontIcon { Glyph = "\uE7E8" } };
            off.Click += async (_, _) => await VpnService.TurnOffAsync();
            menu.Items.Add(off);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var profiles = SettingsService.Current.VpnProfiles;
        var ready = profiles.Select(p => p.Country).ToHashSet();
        foreach (var p in profiles)
        {
            var i = new ToggleMenuFlyoutItem { Text = $"{VpnService.CountryName(p.Country)} · {p.Name}", IsChecked = VpnService.Enabled && VpnService.Selected?.Id == p.Id };
            i.Click += async (_, _) => await VpnService.TurnOnAsync(p);
            menu.Items.Add(i);
        }
        foreach (var c in new[] { "DO" }.Concat(VpnService.FreeCountries).Where(c => !ready.Contains(c)))
        {
            var i = new MenuFlyoutItem { Text = L.F($"{VpnService.CountryName(c)} · falta cargar"), Opacity = 0.6 };
            i.Click += (_, _) => OpenSettings("vpn");
            menu.Items.Add(i);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var cfg = new MenuFlyoutItem { Text = L.T("Configurar países…"), Icon = new FontIcon { Glyph = "\uE713" } };
        cfg.Click += (_, _) => OpenSettings("vpn");
        menu.Items.Add(cfg);
        menu.ShowAt(VpnButton);
    }
}

#if DEBUG
public sealed partial class MainWindow
{
    internal void TestReply(MessageItem i) => OpenReply(i, ReplyBuilder.Mode.Reply);
    internal bool TestCategoryBarVisible => CategoryBar.Visibility == Visibility.Visible;
    internal async Task<string> TestBody()
    {
        var tree = await BodyView.CoreWebView2.CallDevToolsProtocolMethodAsync("DOMSnapshot.captureSnapshot", "{\"computedStyles\":[]}");
        return System.Text.Json.Nodes.JsonNode.Parse(tree)!["strings"]!.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }
    internal bool TestSettingsFits() => _settingsView!.TestFits();
    internal void TestToastAction() => new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer((Button)ToastBar.ActionButton).Invoke();
}
#endif
