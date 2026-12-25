using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using AuroraMail.Data;
using AuroraMail.Helpers;
using AuroraMail.Models;
using AuroraMail.Services;
using AuroraMail.ViewModels;
using AuroraMail.Views;
using H.NotifyIcon;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace AuroraMail;

public sealed partial class MainWindow : Window
{
    public MainViewModel VM { get; }
    public IntPtr Hwnd { get; }

    private bool _syncingNavSelection;
    private List<MessageItem> _dragItems = new();
    private bool _webReady;
    private bool _narrow, _veryNarrow, _navOverlayOpen;
    private SettingsView? _settingsView;

    public MainWindow()
    {
        InitializeComponent();
        Hwnd = WindowNative.GetWindowHandle(this);
        VM = new MainViewModel(DispatcherQueue);

        // Ventana: Mica, barra de título propia, icono, tamaño inicial
        SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "aurora.ico"));
        AppWindow.Title = "Aurora Mail";
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int w = Math.Min(1480, area.Width - 80), h = Math.Min(920, area.Height - 60);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));

        ThemeService.Register(this);
        ThemeService.ApplyAccent(SettingsService.Current.AccentHex);
        Root.ActualThemeChanged += (_, _) => { UpdateThemeGlyph(); UpdateVpnButton(); if (VM.Current != null) RenderBody(VM.Current); };
        UpdateThemeGlyph();

        // Paneles redimensionables
        NavColumn.Width = new GridLength(SettingsService.Current.NavPaneWidth);
        ListColumn.Width = new GridLength(SettingsService.Current.ListPaneWidth);
        NavSplitter.Target = NavColumn; NavSplitter.MinTarget = 200; NavSplitter.MaxTarget = 420;
        ListSplitter.Target = ListColumn; ListSplitter.MinTarget = 300; ListSplitter.MaxTarget = 720;
        NavSplitter.Resized += v => { SettingsService.Current.NavPaneWidth = v; SettingsService.Save(); };
        ListSplitter.Resized += v => { SettingsService.Current.ListPaneWidth = v; SettingsService.Save(); };
        ApplyDensity();

        // Cerrar / minimizar → bandeja del sistema
        AppWindow.Closing += AppWindow_Closing;
        AppWindow.Changed += AppWindow_Changed;

        TitleBar.SizeChanged += (_, _) => UpdateTitleBarRegions();
        TitleBar.Loaded += (_, _) => UpdateTitleBarRegions();
        Root.SizeChanged += (_, e) => UpdateLayoutMode(e.NewSize.Width);

        // Atajos de teclado tipo Gmail
        Root.CharacterReceived += Root_CharacterReceived;
        Root.KeyDown += Root_KeyDown;

        // Eventos del modelo
        VM.ListReloaded += () => { if (VM.Messages.Count > 0) MessageList.ScrollIntoView(VM.Messages[0]); };
        VM.BodyReady += RenderBody;
        VM.UnreadChanged += n => { TrayService.SetUnread(n); TaskbarBadge.Set(Hwnd, n); UpdateStorage(); };
        VM.NavRebuilt += SyncNavSelection;
        VM.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(MainViewModel.Current): UpdateReader(); _ = UpdateThreadAsync(); break;
                case nameof(MainViewModel.ShowCategories): UpdateCategoryBar(); break;
                case nameof(MainViewModel.BodyError): if (VM.BodyError != null) ClearBody(); break;
                case nameof(MainViewModel.SearchQuery):
                case nameof(MainViewModel.IsListEmpty):
                case nameof(MainViewModel.HasAccounts):
                case nameof(MainViewModel.IsFolderSyncing): UpdateEmptyState(); break;
            }
        };
        VM.Attachments.CollectionChanged += (_, _) =>
            AttachmentsScroller.Visibility = VM.Attachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        NotificationService.OpenMessageRequested += id => DispatcherQueue.TryEnqueue(() => { ShowAndFocus(); OpenMessage(id); });
        NotificationService.ShowWindowRequested += () => DispatcherQueue.TryEnqueue(ShowAndFocus);
        OutboxService.Queued += i => DispatcherQueue.TryEnqueue(() => ShowUndoBar(i));
        OutboxService.Sent += i => DispatcherQueue.TryEnqueue(() => ShowToast(L.T("Mensaje enviado"), InfoBarSeverity.Success));
        OutboxService.NotSent += i => DispatcherQueue.TryEnqueue(() => OnNotSent(i));
        OutboxService.Changed += () => DispatcherQueue.TryEnqueue(UpdateOutboxButton);
        VpnService.Changed += () => DispatcherQueue.TryEnqueue(UpdateVpnButton);
        VM.UndoAvailable += (text, undo) => ShowToast(text, InfoBarSeverity.Informational, undo, L.T("Deshacer"), seconds: SettingsService.Current.UndoActionSeconds);
        UpdateVpnButton();

        Root.Loaded += async (_, _) =>
        {
            await VM.LoadAsync();
            SyncNavSelection();
            UpdateEmptyState();
            UpdateStorage();
            UpdateCategoryBar();
            UpdateOutboxButton();
            await InitWebViewAsync();
        };
    }

    // ================= Ventana, bandeja y barra de título =================

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (App.IsExiting || !SettingsService.Current.CloseToTray) { if (!App.IsExiting) { args.Cancel = true; App.ExitApp(); } return; }
        args.Cancel = true;
        HideToTray();
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPresenterChange || args.DidSizeChange)
            if (sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } && SettingsService.Current.CloseToTray && !App.IsExiting)
                DispatcherQueue.TryEnqueue(HideToTray);
    }

    public void HideToTray()
    {
        // Ocultar + modo eficiencia: la app sigue conectada y sincronizando con consumo mínimo.
        this.Hide(enableEfficiencyMode: true);
        if (!SettingsService.Current.BackgroundSync) _ = MailService.SetPausedAsync(true);
        else
        if (!SettingsService.Current.TrayNoticeShown)
        {
            SettingsService.Current.TrayNoticeShown = true;
            SettingsService.Save();
            NotificationService.ShowInfo(L.T("Aurora Mail sigue funcionando en segundo plano"),
                L.T("Seguirás recibiendo notificaciones. Para salir, usa el icono de la bandeja › Salir por completo."));
        }
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);

    public void ShowAndFocus()
    {
        this.Show(disableEfficiencyMode: true);
        _ = MailService.SetPausedAsync(false);
        if (AppWindow.Presenter is OverlappedPresenter p && p.State == OverlappedPresenterState.Minimized) p.Restore();
        Activate();
        SetForegroundWindow(Hwnd);
    }

    private void UpdateTitleBarRegions()
    {
        if (TitleBar.XamlRoot == null) return;
        double scale = TitleBar.XamlRoot.RasterizationScale;
        RightInsetColumn.Width = new GridLength(Math.Max(0, AppWindow.TitleBar.RightInset / scale));
        var rects = new List<RectInt32>();
        foreach (var el in new FrameworkElement[] { SearchBox, TitleButtons, HamburgerButton })
        {
            if (el.Visibility != Visibility.Visible || el.ActualWidth == 0) continue;
            var t = el.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, el.ActualWidth, el.ActualHeight));
            rects.Add(new RectInt32((int)(t.X * scale), (int)(t.Y * scale), (int)(t.Width * scale), (int)(t.Height * scale)));
        }
        InputNonClientPointerSource.GetForWindowId(AppWindow.Id).SetRegionRects(NonClientRegionKind.Passthrough, rects.ToArray());
    }

    /// <summary>Ventanas estrechas: se ocultan las carpetas; muy estrechas: lista o lectura a pantalla completa.</summary>
    private void UpdateLayoutMode(double width)
    {
        _narrow = width < 1100;
        _veryNarrow = width < 760;
        HamburgerButton.Visibility = _narrow ? Visibility.Visible : Visibility.Collapsed;
        bool showNav = !_narrow || _navOverlayOpen;
        NavColumn.Width = showNav ? new GridLength(SettingsService.Current.NavPaneWidth) : new GridLength(0);
        NavPane.Visibility = showNav ? Visibility.Visible : Visibility.Collapsed;
        NavSplitter.Visibility = showNav ? Visibility.Visible : Visibility.Collapsed;
        if (_veryNarrow)
        {
            bool reading = VM.Current != null;
            ListPane.Visibility = reading ? Visibility.Collapsed : Visibility.Visible;
            ListSplitter.Visibility = Visibility.Collapsed;
            ReaderPane.Visibility = reading ? Visibility.Visible : Visibility.Collapsed;
            ListColumn.Width = reading ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            ReaderColumn.Width = reading ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            ReaderBackButton.Visibility = Visibility.Visible;
        }
        else
        {
            ListPane.Visibility = ReaderPane.Visibility = ListSplitter.Visibility = Visibility.Visible;
            ListColumn.Width = new GridLength(SettingsService.Current.ListPaneWidth);
            ReaderColumn.Width = new GridLength(1, GridUnitType.Star);
            ReaderBackButton.Visibility = Visibility.Collapsed;
        }
        DispatcherQueue.TryEnqueue(UpdateTitleBarRegions);
    }

    private void Hamburger_Click(object sender, RoutedEventArgs e)
    {
        _navOverlayOpen = !_navOverlayOpen;
        UpdateLayoutMode(Root.ActualWidth);
    }

    private void ReaderBack_Click(object sender, RoutedEventArgs e)
    {
        MessageList.SelectedItems.Clear();
        VM.ClearReader();
        UpdateLayoutMode(Root.ActualWidth);
    }

    private void UpdateThemeGlyph() =>
        ThemeGlyph.Glyph = Root.ActualTheme == ElementTheme.Dark ? "\uE706" /* sol */ : "\uE708" /* luna */;

    private void ThemeToggle_Click(object sender, RoutedEventArgs e) => ThemeService.Toggle(Root);

    private void ApplyDensity() =>
        MessageList.ItemTemplate = (DataTemplate)Root.Resources[SettingsService.Current.Density == ListDensity.Compact ? "MessageTemplateCompact" : "MessageTemplate"];

    private void UpdateStorage()
    {
        try
        {
            long bytes = new FileInfo(MailDbContext.DbPath).Length;
            var wal = MailDbContext.DbPath + "-wal";
            if (File.Exists(wal)) bytes += new FileInfo(wal).Length;
            double mb = bytes / 1048576.0;
            StorageText.Text = L.F($"Caché local: {mb:0.0} MB");
            StorageBar.Value = Math.Min(StorageBar.Maximum, mb);
        }
        catch { StorageText.Text = L.T("Caché local"); }
    }

    // ================= Navegación =================

    private void SyncNavSelection()
    {
        _syncingNavSelection = true;
        AccountList.SelectedItem = VM.SelectedAccountNav;
        FolderList.SelectedItem = VM.SelectedFolderNav;
        _syncingNavSelection = false;
    }

    private void AccountList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingNavSelection || AccountList.SelectedItem is not NavItem n) return;
        CloseSettings();
        VM.SelectedAccountNav = n;
        VM.ClearReader();
    }

    private void FolderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingNavSelection || FolderList.SelectedItem is not NavItem n) return;
        CloseSettings();
        SearchBox.Text = "";
        VM.SelectedFolderNav = n;
        VM.ClearReader();
        if (_narrow && _navOverlayOpen) { _navOverlayOpen = false; UpdateLayoutMode(Root.ActualWidth); }
    }

    private void FilterBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (VM == null) return;
        VM.Filter = (sender.SelectedItem?.Tag as string) switch
        {
            "Unread" => ListFilter.Unread,
            "Starred" => ListFilter.Starred,
            _ => ListFilter.All
        };
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) =>
        VM.Search(args.QueryText);

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput && string.IsNullOrEmpty(sender.Text) && VM.SearchQuery != null)
            VM.Search(null);
    }

    private void FocusSearch_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        SearchBox.Focus(FocusState.Keyboard);
        args.Handled = true;
    }

    private void SyncNow_Click(object sender, RoutedEventArgs e)
    {
        MailService.WakeAll();
        UpdateStorage();
    }

    // ================= Lista de mensajes =================

    private List<MessageItem> SelectedMessages()
    {
        var list = MessageList.SelectedItems.OfType<MessageItem>().ToList();
        if (list.Count == 0 && VM.CurrentItem != null) list.Add(VM.CurrentItem);
        return list;
    }

    private async void MessageList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = MessageList.SelectedItems.OfType<MessageItem>().ToList();
        BulkBar.Visibility = selected.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        BulkText.Text = L.F($"{selected.Count} seleccionados");
        if (selected.Count == 1 && selected[0] != VM.CurrentItem)
        {
            var open = VM.OpenAsync(selected[0]);
            if (_veryNarrow) UpdateLayoutMode(Root.ActualWidth);
            await open;
        }
    }

    private async void Star_Click(object sender, RoutedEventArgs e)
    {
        var el = sender as FrameworkElement;
        if ((el?.Tag as MessageItem ?? el?.DataContext as MessageItem) is { } item)
        {
            await VM.ToggleFlagAsync(new[] { item });
            UpdateReaderStar();
        }
    }

    private void MessageList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not MessageItem item) return;
        if (!MessageList.SelectedItems.Contains(item))
        {
            MessageList.SelectedItems.Clear();
            MessageList.SelectedItems.Add(item);
        }
        var items = SelectedMessages();
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Func<Task> action) =>
            menu.Items.Add(new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } }.Also(i => i.Click += async (_, _) => await action()));

        if (items.Count == 1)
        {
            Add(L.T("Responder"), "\uE97A", () => { OpenReply(items[0], ReplyBuilder.Mode.Reply); return Task.CompletedTask; });
            Add(L.T("Reenviar"), "\uE72D", () => { OpenReply(items[0], ReplyBuilder.Mode.Forward); return Task.CompletedTask; });
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        bool anyUnread = items.Any(i => !i.IsRead);
        Add(anyUnread ? L.T("Marcar como leído") : L.T("Marcar como no leído"), anyUnread ? "\uE8C3" : "\uE715", () => VM.SetReadAsync(items, anyUnread));
        Add(items.Any(i => !i.IsFlagged) ? L.T("Destacar") : L.T("Quitar destacado"), "\uE734", () => VM.ToggleFlagAsync(items));
        Add(L.T("Archivar"), "\uE7B8", () => RunMove(items, FolderKind.Archive));
        var snooze = new MenuFlyoutSubItem { Text = L.T("Posponer"), Icon = new FontIcon { Glyph = "\uE823" } };
        foreach (var i in SnoozeItems(items)) snooze.Items.Add(i);
        menu.Items.Add(snooze);
        var tags = new MenuFlyoutSubItem { Text = L.T("Etiqueta"), Icon = new FontIcon { Glyph = "\uE8EC" } };
        foreach (var i in TagItems(items)) tags.Items.Add(i);
        menu.Items.Add(tags);
        if (AllIn(items, FolderKind.Trash))
        {
            Add(L.T("Restaurar a Recibidos"), "\uE777", () => RunMove(items, FolderKind.Inbox));
            Add(L.T("Eliminar definitivamente"), "\uE74D", () => DeleteSelectedAsync(items));
        }
        else
        {
            Add(AllIn(items, FolderKind.Spam) ? L.T("No es spam") : L.T("Marcar como spam"), "\uE730", () => SpamOrNotAsync(items));
            Add(L.T("Eliminar"), "\uE74D", () => DeleteSelectedAsync(items));
        }
        if (items.Select(i => i.Model.AccountId).Distinct().Count() == 1)
        {
            var sub = new MenuFlyoutSubItem { Text = L.T("Mover a"), Icon = new FontIcon { Glyph = "\uE8DE" } };
            foreach (var f in VM.MoveTargets(items[0].Model.AccountId).Where(f => f.Id != items[0].Model.FolderId))
            {
                var target = f;
                var mi = new MenuFlyoutItem { Text = f.Title };
                mi.Click += async (_, _) => await VM.MoveAsync(items, target);
                sub.Items.Add(mi);
            }
            menu.Items.Add(sub);
        }
        menu.ShowAt(MessageList, e.GetPosition(MessageList));
        e.Handled = true;
    }

    private async Task RunMove(IList<MessageItem> items, FolderKind kind)
    {
        if (items.Count == 0) return;
        var err = await VM.MoveToKindAsync(items, kind);
        if (err != null) ShowToast(err, InfoBarSeverity.Warning);
    }

    private void MessageList_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        _dragItems = e.Items.OfType<MessageItem>().ToList();
        e.Data.SetText(L.F($"{_dragItems.Count} mensajes"));
        e.Data.RequestedOperation = DataPackageOperation.Move;
    }

    private void NavList_DragOver(object sender, DragEventArgs e)
    {
        if (_dragItems.Count == 0) return;
        e.AcceptedOperation = DataPackageOperation.Move;
        if ((e.OriginalSource as FrameworkElement)?.DataContext is NavItem n)
            e.DragUIOverride.Caption = L.F($"Mover a {n.Title}");
    }

    private async void NavList_Drop(object sender, DragEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is NavItem n && _dragItems.Count > 0)
            await VM.DropOnAsync(_dragItems, n);
        _dragItems = new();
    }

    private async void LoadMore_Click(object sender, RoutedEventArgs e)
    {
        LoadMoreButton.IsEnabled = EmptySearchServer.IsEnabled = false;
        bool search = VM.SearchQuery != null;
        LoadMoreButton.Content = EmptySearchServer.Content = search ? L.T("Buscando en el servidor…") : L.T("Cargando…");
        try
        {
            if (search)
            {
                var (added, errors) = await VM.SearchServerAsync();
                if (errors.Count > 0) ShowToast(L.T("No se pudo buscar en: ") + string.Join("; ", errors), InfoBarSeverity.Warning);
                else ShowToast(added == 0 ? L.T("No hay más resultados en el servidor") : added == 1 ? L.T("1 resultado más del servidor") : L.F($"{added} resultados más del servidor"), InfoBarSeverity.Informational);
            }
            else await VM.LoadMoreAsync();
        }
        finally { LoadMoreButton.IsEnabled = EmptySearchServer.IsEnabled = true; UpdateEmptyState(); }
    }

    private void UpdateEmptyState()
    {
        ListEmpty.Visibility = VM.IsListEmpty ? Visibility.Visible : Visibility.Collapsed;
        LoadMoreButton.Visibility = VM.IsListEmpty ? Visibility.Collapsed : Visibility.Visible;
        LoadMoreButton.Content = VM.SearchQuery != null ? L.T("Buscar también en el servidor") : L.T("Cargar más mensajes");
        EmptySearchServer.Content = L.T("Buscar en el servidor");
        EmptySearchServer.Visibility = VM.SearchQuery != null && VM.HasAccounts ? Visibility.Visible : Visibility.Collapsed;
        EmptyAddAccount.Visibility = VM.HasAccounts ? Visibility.Collapsed : Visibility.Visible;
        bool syncing = VM.IsFolderSyncing && VM.HasAccounts && VM.SearchQuery == null;
        ListSyncRing.IsActive = syncing;
        ListSyncRing.Visibility = syncing ? Visibility.Visible : Visibility.Collapsed;
        ListEmptyIcon.Visibility = syncing ? Visibility.Collapsed : Visibility.Visible;
        ListEmptyText.Text = !VM.HasAccounts ? L.T("Conecta tu primera cuenta de correo")
            : VM.SearchQuery != null ? L.T("Sin resultados")
            : syncing ? L.T("Sincronizando esta carpeta…") : L.T("No hay mensajes aquí");
    }

    private async void BulkRead_Click(object sender, RoutedEventArgs e) => await VM.SetReadAsync(SelectedMessages(), true);
    private async void BulkUnread_Click(object sender, RoutedEventArgs e) => await VM.SetReadAsync(SelectedMessages(), false);
    private async void BulkFlag_Click(object sender, RoutedEventArgs e) => await VM.ToggleFlagAsync(SelectedMessages());
    private async void Archive_Click(object sender, RoutedEventArgs e) => await RunMove(SelectedMessages(), FolderKind.Archive);
    private async void Spam_Click(object sender, RoutedEventArgs e) => await SpamOrNotAsync(SelectedMessages());
    private async void Delete_Click(object sender, RoutedEventArgs e) => await DeleteSelectedAsync(SelectedMessages());

    private bool AllIn(IList<MessageItem> items, FolderKind kind) => items.Count > 0 && items.All(i => VM.KindOf(i.Model) == kind);

    /// <summary>En Spam, el botón de spam funciona como «No es spam» (vuelve a Recibidos).</summary>
    private Task SpamOrNotAsync(IList<MessageItem> items) => AllIn(items, FolderKind.Spam)
        ? RunMove(items, FolderKind.Inbox)
        : RunMove(items, FolderKind.Spam);

    /// <summary>Eliminar: desde la Papelera es definitivo, así que se pide confirmación.</summary>
    private async Task DeleteSelectedAsync(IList<MessageItem> items)
    {
        if (items.Count == 0) return;
        int permanent = items.Count(i => VM.KindOf(i.Model) == FolderKind.Trash);
        if (permanent > 0)
        {
            var dlg = new ContentDialog
            {
                XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme,
                Title = permanent == 1 ? L.T("¿Eliminar definitivamente este mensaje?") : L.F($"¿Eliminar definitivamente {permanent} mensajes?"),
                Content = L.T("Están en la Papelera: se borrarán del servidor y no se podrán recuperar."),
                PrimaryButtonText = L.T("Eliminar"), CloseButtonText = L.T("Cancelar"), DefaultButton = ContentDialogButton.Close
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        }
        await VM.DeleteAsync(items);
    }

    // ================= Panel de lectura =================

    private void UpdateReader()
    {
        var m = VM.Current;
        ReaderEmpty.Visibility = m == null ? Visibility.Visible : Visibility.Collapsed;
        ReaderContent.Visibility = m == null ? Visibility.Collapsed : Visibility.Visible;
        if (_veryNarrow) UpdateLayoutMode(Root.ActualWidth);
        if (m == null) { ClearBody(); return; }

        ReaderSubject.Text = L.Subject(m.Subject);
        ReaderFromName.Text = string.IsNullOrWhiteSpace(m.FromName) ? m.FromAddress : m.FromName;
        ReaderFromAddress.Text = $"  <{m.FromAddress}>";
        ReaderTo.Text = L.T("Para: ") + m.To + (string.IsNullOrEmpty(m.Cc) ? "" : "   CC: " + m.Cc);
        ReaderDate.Text = m.Date.LocalDateTime.ToString("ddd d MMM yyyy, HH:mm");
        ReaderInitials.Text = AvatarHelper.Initials(m.FromName, m.FromAddress);
        ReaderAvatar.Fill = ThemeService.Brush(AvatarHelper.ColorFor(m.FromAddress));
        var acc = VM.Accounts.GetValueOrDefault(m.AccountId);
        ReaderAccountDot.Fill = ThemeService.Brush(acc?.ColorHex ?? "#8B9CFF");
        ReaderAccount.Text = acc == null ? "" : (string.IsNullOrWhiteSpace(acc.Alias) ? acc.Email : acc.Alias);
        ReaderAccountChip.Visibility = VM.Accounts.Count > 1 ? Visibility.Visible : Visibility.Collapsed; // con una cuenta no aporta
        SyncAlwaysImagesToggle();
        EditDraftButton.Visibility = VM.KindOf(m) == FolderKind.Drafts ? Visibility.Visible : Visibility.Collapsed;
        QuickReplyBox.PlaceholderText = L.F($"Responder a {ReaderFromName.Text}…");
        ImagesBar.Visibility = Visibility.Collapsed;
        SummaryPanel.Visibility = Visibility.Collapsed;
        ReaderAiButton.Visibility = SettingsService.Current.AiEnabled ? Visibility.Visible : Visibility.Collapsed;
        UpdateReaderStar();
        if (!m.BodyLoaded) ClearBody();
    }

    private void UpdateReaderStar() =>
        ReaderStarGlyph.Glyph = VM.CurrentItem?.IsFlagged == true ? "\uE735" : "\uE734";

    internal CoreWebView2Environment? WebEnvironment => BodyView.CoreWebView2?.Environment;

    private async Task InitWebViewAsync()
    {
        try
        {
            await BodyView.EnsureCoreWebView2Async();
            var core = BodyView.CoreWebView2;
            core.Settings.IsScriptEnabled = false;          // el correo nunca ejecuta JavaScript
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsWebMessageEnabled = false;
            RemoteContent.Attach(core, () => VM.AllowRemoteImages);
            core.NavigationStarting += (s, e) =>
            {
                if (!e.IsUserInitiated && IsOwnPage(e.Uri)) return;
                e.Cancel = true; // los enlaces se abren en el navegador del sistema
                if (e.IsUserInitiated) FollowLink(e.Uri); // sin clic (redirección del correo) no se abre nada
            };
            core.NewWindowRequested += (s, e) =>
            {
                e.Handled = true;
                if (e.IsUserInitiated) FollowLink(e.Uri);
            };
            _webReady = true;
            if (VM.Current?.BodyLoaded == true) RenderBody(VM.Current);
        }
        catch (Exception ex)
        {
            App.Log(ex);
            ShowToast(L.T("No se pudo iniciar el visor de mensajes (WebView2). Instala el WebView2 Runtime."), InfoBarSeverity.Error);
        }
    }

    /// <summary>
    /// Páginas que carga la propia app (NavigateToString llega como «data:», los mensajes enormes como archivo temporal).
    /// Se reconocen por la dirección: con un permiso de un solo uso, vaciar y cargar seguidos cancelaba la segunda
    /// y quedaba a la vista el cuerpo del mensaje anterior. Un correo no puede navegar a «data:»: el motor lo bloquea.
    /// </summary>
    private static bool IsOwnPage(string uri) =>
        uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase) || uri == "about:blank" ||
        uri == new Uri(Path.Combine(AppPaths.TempDir, "message.html")).AbsoluteUri;

    private static readonly Regex RemoteImg = new("<img[^>]+src\\s*=\\s*[\"']?https?:", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private void RenderBody(MailMessage m)
    {
        if (!_webReady || m.BodyHtml == null || VM.Current?.Id != m.Id) return;
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        bool plain = m.BodyHtml.StartsWith("<pre style", StringComparison.Ordinal);
        string panel = dark ? "#12151B" : "#FFFFFF", text = dark ? "#E8EAF0" : "#151821", link = SettingsService.Current.AccentHex;
        // Los correos HTML se diseñan para fondo blanco: en modo oscuro van en una "tarjeta" clara.
        string card = plain ? $"color:{text};" : $"background:#FFFFFF;color:#151821;border-radius:12px;padding:20px;{(dark ? "" : "border:1px solid #D8DCE5;")}";
        string html = $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src data: http: https:; media-src data: http: https:; font-src data: http: https:; style-src 'unsafe-inline' http: https:; base-uri 'none'; form-action 'none'\"><meta name=\"color-scheme\" content=\"{(dark ? "dark" : "light")}\">" +
                      $"<style>html,body{{margin:0;background:{panel};}}body{{padding:8px 8px 16px;font-family:'Segoe UI Variable Text','Segoe UI',sans-serif;font-size:14px;line-height:1.5;}}" +
                      $".aurora-card{{{card}overflow-wrap:anywhere;}}.aurora-card img{{max-width:100%;height:auto;}}a{{color:{(plain ? link : "#1a5fd6")};}}" +
                      $"::-webkit-scrollbar{{width:10px}}::-webkit-scrollbar-thumb{{background:{(dark ? "#2A303C" : "#D8DCE5")};border-radius:5px}}</style></head>" +
                      $"<body><div class=\"aurora-card\">{LinkSafety.StripActive(m.BodyHtml)}</div></body></html>";
        ImagesBar.Visibility = !VM.AllowRemoteImages && RemoteImg.IsMatch(m.BodyHtml) ? Visibility.Visible : Visibility.Collapsed;
        BodyView.DefaultBackgroundColor = ThemeService.ToColor(panel);
        if (html.Length < 1_500_000) BodyView.CoreWebView2.NavigateToString(html);
        else
        {
            // NavigateToString tiene un límite de ~2 MB: los mensajes grandes van por archivo temporal.
            Directory.CreateDirectory(AppPaths.TempDir);
            var file = Path.Combine(AppPaths.TempDir, "message.html");
            File.WriteAllText(file, html);
            BodyView.CoreWebView2.Navigate(new Uri(file).AbsoluteUri);
        }
    }

    /// <summary>Vacía el visor (al cambiar de mensaje o si falla la descarga) para no mostrar el cuerpo del anterior.</summary>
    private void ClearBody()
    {
        if (!_webReady) return;
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        BodyView.CoreWebView2.NavigateToString($"<html><body style=\"background:{(dark ? "#12151B" : "#FFFFFF")}\"></body></html>");
    }

    private void ShowImages_Click(object sender, RoutedEventArgs e)
    {
        VM.AllowRemoteImages = true;
        ImagesBar.Visibility = Visibility.Collapsed;
        if (VM.Current != null) RenderBody(VM.Current);
    }

    // ---------- «Mostrar siempre las imágenes» (apagado por defecto = imágenes remotas bloqueadas) ----------

    private bool _syncingImagesToggle;

    /// <summary>Refleja en el botón la preferencia guardada (también puede cambiarse en Configuración › Privacidad).</summary>
    private void SyncAlwaysImagesToggle()
    {
        _syncingImagesToggle = true;
        AlwaysImagesToggle.IsChecked = !SettingsService.Current.BlockRemoteImages;
        _syncingImagesToggle = false;
    }

    private void AlwaysImagesToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingImagesToggle) return;
        SetAlwaysShowImages(AlwaysImagesToggle.IsChecked == true);
    }

    private void AlwaysImagesLink_Click(object sender, RoutedEventArgs e) => SetAlwaysShowImages(true);

    private void SetAlwaysShowImages(bool always)
    {
        SettingsService.Current.BlockRemoteImages = !always;
        SettingsService.Save();
        SyncAlwaysImagesToggle();
        VM.AllowRemoteImages = always;
        ImagesBar.Visibility = Visibility.Collapsed;
        if (VM.Current is { BodyLoaded: true } m) RenderBody(m);
        ShowToast(always ? L.T("Las imágenes de los mensajes se mostrarán siempre.") : L.T("Imágenes remotas bloqueadas de nuevo (más privacidad)."),
                  InfoBarSeverity.Informational);
    }

    // ================= Adjuntos: Abrir · Guardar en Descargas · Guardar como… · Guardar todos =================

    private void Attachment_Click(object sender, RoutedEventArgs e)
    {
        // El adjunto llega en Tag ({x:Bind}); en ItemsRepeater el DataContext no siempre está asignado.
        var el = sender as FrameworkElement;
        var a = (el?.Tag as AttachmentItem) ?? (el?.DataContext as AttachmentItem);
        if (a == null || VM.Current is not { } m)
        {
            App.Trace($"Adjunto: clic sin datos (tag={el?.Tag?.GetType().Name ?? "null"}, mensaje={(VM.Current != null)})");
            return;
        }
        var menu = new MenuFlyout();
        void Add(string text, string glyph, Func<Task> action)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
        Add(L.T("Abrir"), "", () => OpenAttachmentAsync(m, a));
        if (AttachmentSafety.CanPreview(a.Name)) Add(L.T("Vista previa"), "\uE7B3", () => PreviewAttachmentAsync(m, a));
        if (a.Name.EndsWith(".ics", StringComparison.OrdinalIgnoreCase)) Add(L.T("Añadir al calendario"), "\uE787", () => AddInvitationAsync(m, a));
        Add(L.T("Guardar en Descargas"), "", () => SaveAttachmentsToDownloadsAsync(m, new[] { a }));
        Add(L.T("Guardar como…"), "", () => SaveAttachmentAsAsync(m, a));
        if (VM.Attachments.Count > 1)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            Add(L.F($"Guardar todos ({VM.Attachments.Count}) en Descargas"), "", () => SaveAttachmentsToDownloadsAsync(m, VM.Attachments.ToList()));
        }
        menu.ShowAt(el, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
        {
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft // debajo del adjunto
        });
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token, out string path);

    /// <summary>Carpeta Descargas real del usuario (aunque la haya movido a otra unidad).</summary>
    private static string DownloadsFolder()
    {
        try
        {
            if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out var p) == 0 && Directory.Exists(p)) return p;
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    /// <summary>Ruta libre: «factura.pdf», «factura (2).pdf», …</summary>
    private static string UniquePath(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        var stem = Path.GetFileNameWithoutExtension(name); var ext = Path.GetExtension(name);
        for (int i = 2; File.Exists(path); i++) path = Path.Combine(folder, $"{stem} ({i}){ext}");
        return path;
    }

    private async Task<bool> DownloadAttachmentAsync(MailMessage m, AttachmentItem a, string path)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            await Task.Run(() => MailService.SaveAttachmentAsync(m, a.Info, path, cts.Token));
            return true;
        }
        catch (Exception ex)
        {
            App.Log(ex);
            ShowToast(L.F($"No se pudo descargar «{a.Name}»: {MailConnection.Friendly(ex)}"), InfoBarSeverity.Error);
            return false;
        }
    }

    private async Task SaveAttachmentsToDownloadsAsync(MailMessage m, IList<AttachmentItem> items)
    {
        var folder = DownloadsFolder();
        Directory.CreateDirectory(folder);
        ShowToast(items.Count == 1 ? L.F($"Descargando «{items[0].Name}»…") : L.F($"Descargando {items.Count} adjuntos…"), InfoBarSeverity.Informational, autoClose: false);
        string? last = null; int ok = 0;
        foreach (var a in items)
        {
            var path = UniquePath(folder, a.Name);
            if (await DownloadAttachmentAsync(m, a, path)) { ok++; last = path; }
            else return;
        }
        if (last == null) return;
        var shown = last;
        ShowToast(ok == 1 ? L.F($"Guardado en Descargas: {Path.GetFileName(shown)}") : L.F($"{ok} adjuntos guardados en Descargas"),
            InfoBarSeverity.Success,
            () => Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{shown}\"") { UseShellExecute = true }),
            L.T("Mostrar en carpeta"));
    }

    private async Task SaveAttachmentAsAsync(MailMessage m, AttachmentItem a)
    {
        string? target;
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = Path.GetFileNameWithoutExtension(a.Name) };
            var ext = Path.GetExtension(a.Name);
            if (string.IsNullOrEmpty(ext)) ext = ".bin";
            picker.FileTypeChoices.Add(L.F($"Archivo {ext.TrimStart('.').ToUpperInvariant()}"), new List<string> { ext });
            picker.FileTypeChoices.Add(L.T("Todos los archivos"), new List<string> { "." });
            InitializeWithWindow.Initialize(picker, Hwnd);
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            target = file.Path;
        }
        catch (Exception ex)
        {
            // Si el selector de Windows falla, no se bloquea al usuario: se guarda en Descargas.
            App.Log(ex);
            await SaveAttachmentsToDownloadsAsync(m, new[] { a });
            return;
        }
        ShowToast(L.F($"Descargando «{a.Name}»…"), InfoBarSeverity.Informational, autoClose: false);
        if (await DownloadAttachmentAsync(m, a, target))
        {
            var saved = target;
            ShowToast(L.F($"Guardado: {Path.GetFileName(saved)}"), InfoBarSeverity.Success,
                async () => { if (await ConfirmOpenAsync(a.Name)) Process.Start(new ProcessStartInfo(saved) { UseShellExecute = true }); }, L.T("Abrir"));
        }
    }

    /// <summary>Abre el adjunto con su programa (se guarda en una carpeta temporal propia).</summary>
    private async Task OpenAttachmentAsync(MailMessage m, AttachmentItem a)
    {
        if (!await ConfirmOpenAsync(a.Name)) return;
        var folder = Path.Combine(AppPaths.TempDir, "abiertos", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, a.Name);
        ShowToast(L.F($"Abriendo «{a.Name}»…"), InfoBarSeverity.Informational);
        if (!await DownloadAttachmentAsync(m, a, path)) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); ToastBar.IsOpen = false; }
        catch (Exception ex)
        {
            App.Log(ex);
            ShowToast(L.F($"Windows no tiene un programa para abrir «{a.Name}». Usa «Guardar en Descargas»."), InfoBarSeverity.Warning);
        }
    }

    private async void MarkUnread_Click(object sender, RoutedEventArgs e)
    {
        if (VM.CurrentItem is { } item) await VM.SetReadAsync(new[] { item }, false);
    }

    private async void ReaderStar_Click(object sender, RoutedEventArgs e)
    {
        if (VM.CurrentItem is { } item) { await VM.ToggleFlagAsync(new[] { item }); UpdateReaderStar(); }
    }

    private void Move_Click(object sender, RoutedEventArgs e)
    {
        if (VM.CurrentItem is not { } item) return;
        var menu = new MenuFlyout();
        foreach (var f in VM.MoveTargets(item.Model.AccountId).Where(f => f.Id != item.Model.FolderId))
        {
            var target = f;
            var mi = new MenuFlyoutItem { Text = f.Title, Icon = new FontIcon { Glyph = NavItem.GlyphFor(f.Kind) } };
            mi.Click += async (_, _) => await VM.MoveAsync(new[] { item }, target);
            menu.Items.Add(mi);
        }
        menu.ShowAt(MoveButton);
    }

    private void Print_Click(object sender, RoutedEventArgs e)
    {
        if (_webReady) BodyView.CoreWebView2.ShowPrintUI(CoreWebView2PrintDialogKind.Browser);
    }

    private async void ViewSource_Click(object sender, RoutedEventArgs e)
    {
        if (VM.Current is not { } m) return;
        string source;
        try { source = await MailService.GetSourceAsync(m); }
        catch (Exception ex) { ShowToast(L.T("No se pudo descargar el original: ") + MailConnection.Friendly(ex), InfoBarSeverity.Error); return; }
        var box = new TextBox
        {
            Text = source.Length > 400_000 ? source[..400_000] + "\n…" : source, IsReadOnly = true, AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        var dlg = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = L.T("Mensaje original"), CloseButtonText = L.T("Cerrar"),
            Content = new Grid { Width = 760, Height = 520, Children = { box } }
        };
        dlg.Resources["ContentDialogMaxWidth"] = 900.0;
        await dlg.ShowAsync();
    }

    private void Reply_Click(object sender, RoutedEventArgs e) { if (VM.CurrentItem is { } i) OpenReply(i, ReplyBuilder.Mode.Reply); }
    private void ReplyAll_Click(object sender, RoutedEventArgs e) { if (VM.CurrentItem is { } i) OpenReply(i, ReplyBuilder.Mode.ReplyAll); }
    private void Forward_Click(object sender, RoutedEventArgs e) { if (VM.CurrentItem is { } i) OpenReply(i, ReplyBuilder.Mode.Forward); }

    private async void OpenReply(MessageItem item, ReplyBuilder.Mode mode)
    {
        var acc = VM.Accounts.GetValueOrDefault(item.Model.AccountId);
        if (acc == null) return;
        MailMessage full;
        try { full = await FullMessageAsync(item); }
        catch (Exception ex)
        {
            if (mode == ReplyBuilder.Mode.Forward)
            {
                ShowToast(L.T("No se puede reenviar ahora: no se pudo descargar el original. ") + MailConnection.Friendly(ex), InfoBarSeverity.Error);
                return;
            }
            full = item.Model; // sin conexión se puede responder igual, citando el resumen guardado
            ShowToast(L.T("Sin conexión: la respuesta cita solo el principio del original."), InfoBarSeverity.Warning);
        }
        var d = ReplyBuilder.Create(full, mode, acc);
        d.AllowRemoteImages = !SettingsService.Current.BlockRemoteImages || VM.Current?.Id == full.Id && VM.AllowRemoteImages;
        if (mode == ReplyBuilder.Mode.Forward && !await FetchAttachmentsAsync(full, d, "reenviar")) return;
        OpenCompose(d);
    }

    /// <summary>El mensaje con su cuerpo. Lanza una excepción si no se puede descargar.</summary>
    private async Task<MailMessage> FullMessageAsync(MessageItem item)
    {
        if (VM.Current is { BodyLoaded: true } c && c.Id == item.Id) return c;
        var model = item.Model;
        return await Task.Run(() => MailService.LoadBodyAsync(model)) ?? throw new InvalidOperationException(L.T("El mensaje ya no está en el servidor."));
    }

    /// <summary>Baja los adjuntos del original al borrador. Si alguno falla, decide el usuario. false = cancelar.</summary>
    private async Task<bool> FetchAttachmentsAsync(MailMessage m, Draft d, string folderName)
    {
        // La lista sale del propio mensaje, no del panel de lectura: el usuario puede haber abierto otro mientras tanto.
        var pending = string.IsNullOrEmpty(m.AttachmentsJson) ? new() : System.Text.Json.JsonSerializer.Deserialize<List<AttachmentInfo>>(m.AttachmentsJson) ?? new();
        if (pending.Count > 0) ShowToast(L.T("Preparando los adjuntos…"), InfoBarSeverity.Informational);
        while (pending.Count > 0)
        {
            var failed = new List<AttachmentInfo>();
            string why = "";
            foreach (var a in pending)
            {
                // Carpeta propia por adjunto: así se adjunta con su nombre original.
                var folder = Path.Combine(AppPaths.TempDir, folderName, Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, a.FileName);
                try { await Task.Run(() => MailService.SaveAttachmentAsync(m, a, path)); d.Attachments.Add(path); }
                catch (Exception ex) { App.Log(ex); why = MailConnection.Friendly(ex); failed.Add(a); }
            }
            if (failed.Count == 0) break;
            var r = await new ContentDialog
            {
                XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme, Title = L.T("Faltan adjuntos"),
                Content = L.F($"No se pudieron descargar: {string.Join(", ", failed.Select(f => f.FileName))}.\n\nMotivo: {why}"),
                PrimaryButtonText = L.T("Reintentar"), SecondaryButtonText = L.T("Seguir sin ellos"), CloseButtonText = L.T("Cancelar"), DefaultButton = ContentDialogButton.Primary
            }.ShowAsync();
            if (r == ContentDialogResult.None) return false;
            if (r == ContentDialogResult.Secondary) { d.ReplacesDraftMessageId = null; break; } // el borrador original se conserva
            pending = failed;
        }
        return true;
    }

    private static readonly Regex BodyInner = new("<body[^>]*>(.*)</body>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Continúa un borrador del servidor en Redactar (destinatarios, asunto, texto y adjuntos).</summary>
    private async void EditDraft_Click(object sender, RoutedEventArgs e)
    {
        if (VM.CurrentItem is not { } item) return;
        MailMessage m;
        (string Bcc, string? InReplyTo, string? References) extra;
        try
        {
            m = await FullMessageAsync(item);
            var model = m;
            extra = await Task.Run(() => MailService.DraftHeadersAsync(model)); // CCO e hilo solo están en el mensaje completo
        }
        catch (Exception ex) { ShowToast(L.T("No se pudo abrir el borrador: ") + MailConnection.Friendly(ex), InfoBarSeverity.Error); return; }
        var html = m.BodyHtml ?? "";
        var inner = BodyInner.Match(html);
        var d = new Draft
        {
            AccountId = m.AccountId, To = m.To, Cc = m.Cc, Bcc = extra.Bcc, InReplyTo = extra.InReplyTo, References = extra.References,
            Subject = m.Subject == "(sin asunto)" ? "" : m.Subject,
            Html = inner.Success ? inner.Groups[1].Value : html,
            ReplacesDraftMessageId = m.Id
        };
        if (string.IsNullOrWhiteSpace(d.Html)) d.Html = "<p><br></p>";
        if (!await FetchAttachmentsAsync(m, d, "borrador")) return;
        OpenCompose(d);
    }

    private async void QuickReply_Click(object sender, RoutedEventArgs e)
    {
        if (VM.Current is not { } m || string.IsNullOrWhiteSpace(QuickReplyBox.Text)) return;
        var text = QuickReplyBox.Text.Trim();
        var d = ReplyBuilder.QuickReply(m, text);
        QuickReplyBox.Text = "";
        try { OutboxService.Queue(d); }
        catch (Exception ex) { App.Log(ex); QuickReplyBox.Text = text; ShowToast(L.T("No se pudo enviar: ") + ex.Message, InfoBarSeverity.Error); }
        await Task.CompletedTask;
    }

    public void OpenMessage(long id) => _ = VM.OpenByIdAsync(id);

    // ================= Asistente IA (panel de lectura) =================

    private bool EnsureAi()
    {
        if (AiService.IsReady(out var reason)) return true;
        ShowToast(reason, InfoBarSeverity.Warning, () => OpenSettings("ai"), L.T("Configurar"));
        return false;
    }

    private async void AiSummarize_Click(object sender, RoutedEventArgs e)
    {
        if (VM.Current is not { } m || !EnsureAi()) return;
        SummaryPanel.Visibility = Visibility.Visible;
        SummaryText.Text = L.T("Resumiendo…");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var summary = await AiService.SummarizeAsync(m, cts.Token);
            if (VM.Current?.Id == m.Id) SummaryText.Text = summary;
        }
        catch (Exception ex) { SummaryText.Text = L.T("No se pudo resumir: ") + ex.Message; }
    }

    private void CloseSummary_Click(object sender, RoutedEventArgs e) => SummaryPanel.Visibility = Visibility.Collapsed;

    private async void AiSuggest_Click(object sender, RoutedEventArgs e)
    {
        if (VM.Current is not { } m || !EnsureAi()) return;
        QuickReplyBox.PlaceholderText = L.T("El asistente está escribiendo una respuesta…");
        QuickReplyBox.IsEnabled = false;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var acc = VM.Accounts.GetValueOrDefault(m.AccountId);
            var reply = await AiService.SuggestReplyAsync(m, acc?.DisplayName, cts.Token);
            if (VM.Current?.Id == m.Id) { QuickReplyBox.Text = reply; QuickReplyBox.Focus(FocusState.Programmatic); }
        }
        catch (Exception ex) { ShowToast(L.T("Asistente IA: ") + ex.Message, InfoBarSeverity.Error); }
        finally { QuickReplyBox.IsEnabled = true; QuickReplyBox.PlaceholderText = L.F($"Responder a {ReaderFromName.Text}…"); }
    }

    private void AiReplyCompose_Click(object sender, RoutedEventArgs e)
    {
        // Abre Responder; en la ventana Redactar, «Asistente IA» redacta usando el mensaje original como contexto.
        if (VM.CurrentItem is { } i && EnsureAi()) OpenReply(i, ReplyBuilder.Mode.Reply);
    }

    // ================= Redactar, cuentas, configuración =================

    private void Compose_Click(object sender, RoutedEventArgs e) => OpenCompose(null);

    public void OpenCompose(Draft? draft)
    {
        if (VM.Accounts.Count == 0) { ShowAndFocus(); AddAccount_Click(this, new RoutedEventArgs()); return; }
        draft ??= new Draft
        {
            AccountId = VM.SelectedAccountNav is { Kind: NavKind.AccountHeader } a ? a.AccountId : VM.Accounts.Keys.First()
        };
        if (!VM.Accounts.ContainsKey(draft.AccountId)) draft.AccountId = VM.Accounts.Keys.First();
        var w = new ComposeWindow(draft, VM.Accounts.Values.ToList());
        w.Activate();
    }

    private async void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new AddAccountDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.ActualTheme };
        await dlg.ShowAsync();
        if (dlg.CreatedAccount is { } acc) await OnAccountAdded(acc);
    }

    public async Task OnAccountAdded(Account acc)
    {
        MailService.Start(acc);
        await VM.ReloadNavAsync();
        ShowToast(L.F($"Cuenta {acc.Email} conectada. Sincronizando…"), InfoBarSeverity.Success);
    }

    private void Accounts_Click(object sender, RoutedEventArgs e) => OpenSettings("accounts");
    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings(null);

    public void OpenSettings(string? section = null)
    {
        ShowAndFocus();
        _settingsView ??= new SettingsView(this);
        if (SettingsHost.Children.Count == 0) SettingsHost.Children.Add(_settingsView);
        _settingsView.Open(section);
        SettingsHost.Visibility = Visibility.Visible;
        ContentGrid.Visibility = Visibility.Collapsed;
    }

    public void CloseSettings()
    {
        if (SettingsHost.Visibility != Visibility.Visible) return;
        SettingsHost.Visibility = Visibility.Collapsed;
        ContentGrid.Visibility = Visibility.Visible;
    }

    /// <summary>Tras cambiar ajustes que afectan a la vista (densidad, cuentas…).</summary>
    public async Task OnSettingsChanged(bool accountsChanged)
    {
        ApplyDensity();
        VM.SettingsChanged();
        if (!accountsChanged) await VM.ReloadMessagesAsync();
        if (accountsChanged) { await VM.ReloadNavAsync(); await VM.ReloadMessagesAsync(scrollTop: true); }
        UpdateStorage();
    }

    // ================= Avisos (deshacer envío, errores) =================

    private DispatcherTimer? _toastTimer;

    public void ShowToast(string message, InfoBarSeverity severity, Action? action = null, string? actionText = null, bool autoClose = true, int seconds = 0)
    {
        ToastBar.Message = message;
        ToastBar.Severity = severity;
        if (action != null)
        {
            var b = new Button { Content = actionText ?? L.T("Aceptar") };
            b.Click += (_, _) => { ToastBar.IsOpen = false; action(); };
            ToastBar.ActionButton = b;
        }
        else ToastBar.ActionButton = null;
        ToastBar.IsOpen = true;
        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds > 0 ? seconds : autoClose ? 5 : Math.Max(4, SettingsService.Current.UndoSendSeconds + 1)) };
        _toastTimer.Tick += (_, _) => { ToastBar.IsOpen = false; _toastTimer?.Stop(); };
        _toastTimer.Start();
    }

    // ================= Atajos de teclado =================

    private bool TypingInTextField()
    {
        var focused = FocusManager.GetFocusedElement(Root.XamlRoot);
        return focused is TextBox or AutoSuggestBox or PasswordBox or RichEditBox or Microsoft.UI.Xaml.Controls.WebView2;
    }

    private void Root_CharacterReceived(UIElement sender, CharacterReceivedRoutedEventArgs e)
    {
        if (TypingInTextField() || SettingsHost.Visibility == Visibility.Visible) return;
        var item = VM.CurrentItem;
        switch (char.ToLowerInvariant(e.Character))
        {
            case 'c': OpenCompose(null); break;
            case 'r' when item != null: OpenReply(item, ReplyBuilder.Mode.Reply); break;
            case 'a' when item != null: OpenReply(item, ReplyBuilder.Mode.ReplyAll); break;
            case 'f' when item != null: OpenReply(item, ReplyBuilder.Mode.Forward); break;
            case 'e': _ = RunMove(SelectedMessages(), FolderKind.Archive); break;
            case '#': _ = DeleteSelectedAsync(SelectedMessages()); break;
            case 's' when item != null: ReaderStar_Click(this, new RoutedEventArgs()); break;
            case 'u' when item != null: _ = VM.SetReadAsync(new[] { item }, !item.IsRead); break;
            case 'j': MoveSelection(+1); break;
            case 'k': MoveSelection(-1); break;
            case '/': SearchBox.Focus(FocusState.Keyboard); break;
            default: return;
        }
        e.Handled = true;
    }

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && SettingsHost.Visibility == Visibility.Visible) { CloseSettings(); e.Handled = true; return; }
        if (TypingInTextField()) return;
        if (e.Key == Windows.System.VirtualKey.Delete) { _ = DeleteSelectedAsync(SelectedMessages()); e.Handled = true; }
    }

    private void MoveSelection(int delta)
    {
        if (VM.Messages.Count == 0) return;
        int idx = VM.CurrentItem == null ? -1 : VM.Messages.IndexOf(VM.CurrentItem);
        idx = Math.Clamp(idx + delta, 0, VM.Messages.Count - 1);
        MessageList.SelectedItems.Clear();
        MessageList.SelectedItem = VM.Messages[idx];
        MessageList.ScrollIntoView(VM.Messages[idx]);
    }
}

internal static class ObjectExtensions
{
    public static T Also<T>(this T obj, Action<T> action) { action(obj); return obj; }
}
