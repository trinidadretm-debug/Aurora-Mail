using AuroraMail.Helpers;
using System.Collections.ObjectModel;
using System.Text.Json;
using AuroraMail.Data;
using AuroraMail.Models;
using AuroraMail.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.UI.Dispatching;

namespace AuroraMail.ViewModels;

public enum ListFilter { All, Unread, Starred }

/// <summary>
/// Estado de la ventana principal. La navegación tiene dos niveles:
/// ámbito (Todas las bandejas o una cuenta) + carpeta (Recibidos, Enviados… o una carpeta IMAP propia).
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private const int PageSize = 300;
    private static readonly FolderKind[] StandardKinds =
        { FolderKind.Inbox, FolderKind.Flagged, FolderKind.Sent, FolderKind.Drafts, FolderKind.Archive, FolderKind.Spam, FolderKind.Trash };

    private readonly DispatcherQueue _ui;
    private Dictionary<int, Account> _accounts = new();
    private Dictionary<int, MailFolder> _folders = new();
    private int _pageCount = 1;
    private CancellationTokenSource? _bodyCts;

    public ObservableCollection<NavItem> AccountItems { get; } = new();
    public ObservableCollection<NavItem> FolderItems { get; } = new();
    public ObservableCollection<MessageItem> Messages { get; } = new();
    public ObservableCollection<AttachmentItem> Attachments { get; } = new();
    public IReadOnlyDictionary<int, Account> Accounts => _accounts;

    [ObservableProperty] private NavItem? _selectedAccountNav;
    [ObservableProperty] private NavItem? _selectedFolderNav;
    [ObservableProperty] private string _listTitle = L.T("Recibidos");
    [ObservableProperty] private string _listSubtitle = "";
    [ObservableProperty] private ListFilter _filter = ListFilter.All;
    [ObservableProperty] private string? _searchQuery;
    [ObservableProperty] private bool _hasAccounts;
    [ObservableProperty] private bool _isListEmpty;

    [ObservableProperty] private string _syncText = L.T("Sin cuentas");
    [ObservableProperty] private string _syncGlyph = "";
    [ObservableProperty] private bool _isSyncing;
    [ObservableProperty] private int _totalUnread;

    // Panel de lectura
    [ObservableProperty] private MailMessage? _current;
    [ObservableProperty] private MessageItem? _currentItem;
    [ObservableProperty] private bool _isLoadingBody;
    [ObservableProperty] private string? _bodyError;
    [ObservableProperty] private bool _allowRemoteImages;

    public event Action? ListReloaded;
    public event Action<MailMessage>? BodyReady;
    public event Action<int>? UnreadChanged;
    /// <summary>La navegación se reconstruyó (la vista debe reflejar la selección).</summary>
    public event Action? NavRebuilt;

    public MainViewModel(DispatcherQueue ui)
    {
        _ui = ui;
        MailService.NewMessages += (a, msgs) => _ui.TryEnqueue(() => OnNewMessages(a, msgs));
        MailService.FolderChanged += (a, f) => _ui.TryEnqueue(() => OnFolderChanged(a, f));
        MailService.FoldersChanged += () => _ui.TryEnqueue(QueueNavRefresh);
        MailService.StateChanged += () => _ui.TryEnqueue(UpdateSyncState);
        MetaService.Changed += () => _ui.TryEnqueue(QueueReload);
        MailService.MessagesNoLongerUnread += ids => NotificationService.Remove(ids);
    }

    // ---------- Navegación ----------

    public async Task LoadAsync()
    {
        await ReloadNavAsync();
        await ReloadMessagesAsync(scrollTop: true);
        UpdateSyncState();
    }

    private int? ScopeAccountId => SelectedAccountNav is { Kind: NavKind.AccountHeader } a ? a.AccountId : null;

    private IEnumerable<int> ScopeAccountIds() => ScopeAccountId is int id
        ? new[] { id }
        : _accounts.Values.Where(a => a.IncludeInUnified).Select(a => a.Id);

    public async Task ReloadNavAsync()
    {
        using var db = new MailDbContext();
        var accounts = await db.Accounts.AsNoTracking().OrderBy(a => a.SortOrder).ThenBy(a => a.Id).ToListAsync();
        _folders = (await db.Folders.AsNoTracking().ToListAsync()).ToDictionary(f => f.Id);
        _accounts = accounts.ToDictionary(a => a.Id);
        HasAccounts = accounts.Count > 0;

        var accKey = SelectedAccountNav?.Key;
        AccountItems.Clear();
        AccountItems.Add(new NavItem { Kind = NavKind.Unified, Title = L.T("Todas las bandejas"), Glyph = "" });
        foreach (var a in accounts)
            AccountItems.Add(new NavItem
            {
                Kind = NavKind.AccountHeader, AccountId = a.Id, AccountColor = a.ColorHex,
                Title = string.IsNullOrWhiteSpace(a.Alias) ? a.Email : a.Alias,
                Subtitle = string.IsNullOrWhiteSpace(a.Alias) ? "" : a.Email
            });
        _selectedAccountNav = AccountItems.FirstOrDefault(n => n.Key == accKey) ?? AccountItems[0];
        OnPropertyChanged(nameof(SelectedAccountNav));
        RebuildFolders(reselect: true);
        UpdateCounts();
        UpdateAccountStates();
        NavRebuilt?.Invoke();
    }

    /// <summary>Carpetas del ámbito elegido: las estándar agregadas + las propias si es una sola cuenta.</summary>
    private void RebuildFolders(bool reselect)
    {
        var scope = ScopeAccountIds().ToHashSet();
        var prevKind = SelectedFolderNav?.FolderKind ?? FolderKind.Inbox;
        var prevFolderId = SelectedFolderNav?.FolderId ?? 0;
        bool prevSnoozed = SelectedFolderNav?.Kind == NavKind.Snoozed;
        FolderItems.Clear();
        foreach (var k in StandardKinds)
        {
            bool exists = k == FolderKind.Flagged || _folders.Values.Any(f => f.Kind == k && scope.Contains(f.AccountId));
            if (!exists) continue;
            FolderItems.Add(new NavItem
            {
                Kind = k == FolderKind.Flagged ? NavKind.Starred : NavKind.Folder,
                FolderKind = k, Glyph = NavItem.GlyphFor(k), Title = KindTitle(k)
            });
        }
        FolderItems.Add(new NavItem { Kind = NavKind.Snoozed, FolderKind = FolderKind.Other, Glyph = "\uE823", Title = L.T("Pospuestos") });
        if (ScopeAccountId is int accId)
        {
            foreach (var f in _folders.Values.Where(f => f.AccountId == accId && f.Kind is FolderKind.Other or FolderKind.All)
                         .OrderBy(f => f.Kind == FolderKind.All ? 0 : 1).ThenBy(f => f.Title, StringComparer.CurrentCultureIgnoreCase))
                FolderItems.Add(new NavItem
                {
                    Kind = NavKind.Folder, AccountId = accId, FolderId = f.Id, FolderKind = f.Kind,
                    Glyph = NavItem.GlyphFor(f.Kind), Title = f.Title, AccountColor = _accounts[accId].ColorHex
                });
        }
        if (!reselect) return;
        // Si el usuario aún no ha elegido carpeta (p. ej. primera cuenta recién añadida), vamos a Recibidos.
        if (!_userChoseFolder) { prevKind = FolderKind.Inbox; prevFolderId = 0; prevSnoozed = false; }
        var again = FolderItems.FirstOrDefault(n => prevSnoozed ? n.Kind == NavKind.Snoozed : n.Kind != NavKind.Snoozed && (prevFolderId != 0 ? n.FolderId == prevFolderId : n.FolderId == 0 && n.FolderKind == prevKind))
                    ?? FolderItems.FirstOrDefault();
        bool changed = again != SelectedFolderNav;
        _selectedFolderNav = again;
        OnPropertyChanged(nameof(SelectedFolderNav));
        OnPropertyChanged(nameof(ShowCategories));
        UpdateListTitle();
        if (changed) _ = ReloadMessagesAsync(scrollTop: true);
    }

    private bool _userChoseFolder;

    private static string KindTitle(FolderKind k) => k switch
    {
        FolderKind.Inbox => L.T("Recibidos"), FolderKind.Flagged => L.T("Destacados"), FolderKind.Sent => L.T("Enviados"),
        FolderKind.Drafts => L.T("Borradores"), FolderKind.Archive => L.T("Archivo"), FolderKind.Spam => "Spam",
        FolderKind.Trash => L.T("Papelera"), FolderKind.All => L.T("Todos"), _ => k.ToString()
    };

    // ---------- Agrupar refrescos: una ráfaga de cambios (sincronización de varias carpetas) = un solo refresco ----------

    private bool _navRefreshQueued, _reloadQueued;

    private void QueueNavRefresh()
    {
        if (_navRefreshQueued) return;
        _navRefreshQueued = true;
        _ = Task.Delay(300).ContinueWith(_ => _ui.TryEnqueue(async () =>
        {
            _navRefreshQueued = false;
            await RefreshNavCountsAsync();
        }));
    }

    private void QueueReload()
    {
        if (_reloadQueued) return;
        _reloadQueued = true;
        _ = Task.Delay(200).ContinueWith(_ => _ui.TryEnqueue(async () =>
        {
            _reloadQueued = false;
            await ReloadMessagesAsync();
        }));
    }

    private bool _refreshingNav, _navRefreshPending;
    public async Task RefreshNavCountsAsync()
    {
        if (_refreshingNav) { _navRefreshPending = true; return; } // no se pierde: se repite al terminar
        _refreshingNav = true;
        try
        {
            using var db = new MailDbContext();
            var folders = (await db.Folders.AsNoTracking().ToListAsync()).ToDictionary(f => f.Id);
            bool structureChanged = folders.Count != _folders.Count || folders.Keys.Any(k => !_folders.ContainsKey(k));
            _folders = folders;
            if (structureChanged) { RebuildFolders(reselect: true); NavRebuilt?.Invoke(); }
            UpdateCounts();
        }
        finally
        {
            _refreshingNav = false;
            if (_navRefreshPending) { _navRefreshPending = false; QueueNavRefresh(); }
        }
    }

    private static bool CountsUnread(FolderKind k) => k is not (FolderKind.Sent or FolderKind.Drafts or FolderKind.Trash or FolderKind.All);

    private void UpdateCounts()
    {
        int InboxUnread(int accId) => _folders.Values.Where(f => f.AccountId == accId && f.Kind == FolderKind.Inbox).Sum(f => f.UnreadCount);
        foreach (var a in AccountItems)
            a.Unread = a.Kind == NavKind.Unified
                ? _accounts.Values.Where(x => x.IncludeInUnified).Sum(x => InboxUnread(x.Id))
                : InboxUnread(a.AccountId);
        var scope = ScopeAccountIds().ToHashSet();
        foreach (var f in FolderItems)
        {
            if (f.Kind is NavKind.Starred or NavKind.Snoozed) { f.Unread = 0; continue; }
            f.Unread = f.FolderId != 0
                ? (_folders.TryGetValue(f.FolderId, out var one) && CountsUnread(one.Kind) ? one.UnreadCount : 0)
                : CountsUnread(f.FolderKind) ? _folders.Values.Where(x => x.Kind == f.FolderKind && scope.Contains(x.AccountId)).Sum(x => x.UnreadCount) : 0;
        }
        TotalUnread = _accounts.Keys.Sum(InboxUnread);
        UnreadChanged?.Invoke(TotalUnread);
        UpdateListSubtitle();
    }

    partial void OnSelectedAccountNavChanged(NavItem? value)
    {
        if (value == null) return;
        RebuildFolders(reselect: true);
        UpdateCounts();
        NavRebuilt?.Invoke();
        SelectionChanged();
    }

    partial void OnSelectedFolderNavChanged(NavItem? value)
    {
        if (value == null) return;
        _userChoseFolder = true;
        UpdateListTitle();
        SelectionChanged();
    }

    private void UpdateListTitle()
    {
        var folder = SelectedFolderNav?.Title ?? L.T("Recibidos");
        ListTitle = SearchQuery != null ? L.F($"Resultados: {SearchQuery}") : folder;
    }

    private void SelectionChanged()
    {
        SearchQuery = null;
        _pageCount = 1;
        OnPropertyChanged(nameof(ShowCategories));
        UpdateListTitle();
        _ = ReloadMessagesAsync(scrollTop: true);
        // Las carpetas que no son Recibidos no tienen IDLE: se sincronizan también al abrirlas.
        var toSync = FoldersToSync().Where(f => f.Kind != FolderKind.Inbox).ToList();
        if (toSync.Count > 0) _ = SyncVisibleFoldersAsync(toSync);
    }

    private int _syncingCount;
    /// <summary>Hay una carpeta de la vista actual sincronizándose (para no mostrarla como «vacía»).</summary>
    [ObservableProperty] private bool _isFolderSyncing;

    private async Task SyncVisibleFoldersAsync(List<MailFolder> folders)
    {
        IsFolderSyncing = ++_syncingCount > 0;
        try { await Task.WhenAll(folders.Select(f => SafeSync(f.AccountId, f.Id, 0))); }
        finally
        {
            IsFolderSyncing = --_syncingCount > 0;
            await ReloadMessagesAsync();
        }
    }

    /// <summary>Carpetas reales que hay que sincronizar para la vista actual (en Destacados: la carpeta de destacados de Gmail).</summary>
    private IEnumerable<MailFolder> FoldersToSync()
    {
        if (SelectedFolderNav?.Kind == NavKind.Starred)
        {
            var scope = ScopeAccountIds().ToHashSet();
            return _folders.Values.Where(f => f.Kind == FolderKind.Flagged && scope.Contains(f.AccountId));
        }
        return CurrentFolderIds().Select(id => _folders.GetValueOrDefault(id)).OfType<MailFolder>();
    }

    private static async Task SafeSync(int accountId, int folderId, int older)
    {
        try { await MailService.SyncFolderAsync(accountId, folderId, older); } catch { }
    }

    /// <summary>Carpetas reales que forman la vista actual (vacío para Destacados).</summary>
    private List<int> CurrentFolderIds()
    {
        var nav = SelectedFolderNav;
        if (nav == null || nav.Kind is NavKind.Starred or NavKind.Snoozed) return new();
        if (nav.FolderId != 0) return new() { nav.FolderId };
        var scope = ScopeAccountIds().ToHashSet();
        return _folders.Values.Where(f => f.Kind == nav.FolderKind && scope.Contains(f.AccountId)).Select(f => f.Id).ToList();
    }

    partial void OnFilterChanged(ListFilter value) => _ = ReloadMessagesAsync(scrollTop: true);

    public void Search(string? query)
    {
        SearchQuery = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        _pageCount = 1;
        OnPropertyChanged(nameof(ShowCategories));
        UpdateListTitle();
        _ = ReloadMessagesAsync(scrollTop: true);
    }

    /// <summary>Pestañas Principal / Social / Promociones: solo en Recibidos y sin búsqueda.</summary>
    public bool ShowCategories => SettingsService.Current.CategoryTabs && SearchQuery == null &&
                                  SelectedFolderNav is { Kind: NavKind.Folder, FolderKind: FolderKind.Inbox };
    /// <summary>-1 = todo, 0 = Principal, 1 = Social, 2 = Promociones.</summary>
    [ObservableProperty] private int _category = -1;
    partial void OnCategoryChanged(int value) => _ = ReloadMessagesAsync(scrollTop: true);
    public void SettingsChanged() => OnPropertyChanged(nameof(ShowCategories));

    /// <summary>Trae del servidor los correos antiguos que coinciden con la búsqueda actual.</summary>
    public async Task<(int Added, List<string> Errors)> SearchServerAsync()
    {
        if (SearchQuery is not { } q) return (0, new());
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var r = await MailService.SearchServerAsync(q, cts.Token);
        if (SearchQuery == q) await ReloadMessagesAsync();
        return r;
    }

    // ---------- Lista de mensajes ----------

    /// <summary>Correos con una acción que aún se puede deshacer: no se muestran, pero todavía no se ha hecho nada con ellos.</summary>
    private readonly HashSet<long> _hidden = new();

    private IQueryable<MailMessage> BuildQuery(MailDbContext db)
    {
        var now = DateTime.UtcNow;
        IQueryable<MailMessage> q = db.Messages.AsNoTracking();
        if (SearchQuery is { } s)
        {
            // Búsqueda local en todas las cuentas: from:, subject:, has:attachment, is:unread, after:, texto libre.
            foreach (var t in Tokenize(s))
            {
                if (t.StartsWith("from:", StringComparison.OrdinalIgnoreCase))
                {
                    var v = t[5..];
                    q = q.Where(m => EF.Functions.Like(m.FromAddress, $"%{v}%") || EF.Functions.Like(m.FromName, $"%{v}%"));
                }
                else if (t.StartsWith("subject:", StringComparison.OrdinalIgnoreCase))
                {
                    var v = t[8..];
                    q = q.Where(m => EF.Functions.Like(m.Subject, $"%{v}%"));
                }
                else if (t.Equals("has:attachment", StringComparison.OrdinalIgnoreCase)) q = q.Where(m => m.HasAttachments);
                else if (t.Equals("is:unread", StringComparison.OrdinalIgnoreCase)) q = q.Where(m => !m.IsRead);
                else if (t.Equals("is:starred", StringComparison.OrdinalIgnoreCase)) q = q.Where(m => m.IsFlagged);
                else if (t.StartsWith("after:", StringComparison.OrdinalIgnoreCase) && DateTime.TryParse(t[6..], out var after))
                {
                    long ticks = new DateTimeOffset(after).UtcTicks;
                    q = q.Where(m => m.DateTicks >= ticks);
                }
                else if (t.StartsWith("tag:", StringComparison.OrdinalIgnoreCase))
                {
                    var v = t[4..];
                    q = q.Where(m => db.Metas.Any(x => x.AccountId == m.AccountId && x.MessageId == m.MessageId && x.Tag != null && EF.Functions.Like(x.Tag, v)));
                }
                else
                    q = q.Where(m => EF.Functions.Like(m.Subject, $"%{t}%") || EF.Functions.Like(m.FromName, $"%{t}%") ||
                                     EF.Functions.Like(m.FromAddress, $"%{t}%") || EF.Functions.Like(m.Preview, $"%{t}%") ||
                                     (m.BodyText != null && EF.Functions.Like(m.BodyText, $"%{t}%")));
            }
        }
        else if (SelectedFolderNav is { Kind: NavKind.Snoozed })
        {
            var scope = ScopeAccountIds().ToList();
            q = q.Where(m => scope.Contains(m.AccountId) && db.Metas.Any(x => x.AccountId == m.AccountId && x.MessageId == m.MessageId && x.SnoozedUntilUtc > now));
        }
        else if (SelectedFolderNav is { Kind: NavKind.Starred })
        {
            // Destacados = marcados con estrella en cualquier carpeta + la carpeta de destacados del servidor (Gmail).
            var scope = ScopeAccountIds().ToList();
            var flaggedFolders = _folders.Values.Where(f => f.Kind == FolderKind.Flagged && scope.Contains(f.AccountId)).Select(f => f.Id).ToList();
            q = q.Where(m => (m.IsFlagged && scope.Contains(m.AccountId)) || flaggedFolders.Contains(m.FolderId));
        }
        else
        {
            var ids = CurrentFolderIds();
            q = q.Where(m => ids.Contains(m.FolderId));
            if (SelectedFolderNav?.FolderKind == FolderKind.Inbox)
                q = q.Where(m => !db.Metas.Any(x => x.AccountId == m.AccountId && x.MessageId == m.MessageId && x.SnoozedUntilUtc > now));
            if (ShowCategories && Category >= 0)
                q = Category == 0 ? q.Where(m => m.Category <= 0) : q.Where(m => m.Category == Category);
        }
        if (_hidden.Count > 0) { var hidden = _hidden.ToList(); q = q.Where(m => !hidden.Contains(m.Id)); }
        return Filter switch
        {
            ListFilter.Unread => q.Where(m => !m.IsRead),
            ListFilter.Starred => q.Where(m => m.IsFlagged),
            _ => q
        };
    }

    internal static IEnumerable<string> Tokenize(string s)
    {
        var parts = new List<string>();
        var cur = new System.Text.StringBuilder();
        bool quoted = false;
        foreach (var c in s)
        {
            if (c == '"') { quoted = !quoted; continue; }
            if (c == ' ' && !quoted) { if (cur.Length > 0) parts.Add(cur.ToString()); cur.Clear(); continue; }
            cur.Append(c);
        }
        if (cur.Length > 0) parts.Add(cur.ToString());
        return parts;
    }

    private sealed record Row(MailMessage Model, IReadOnlyList<MailMessage> Thread, string? Tag);

    private async Task<List<Row>> QueryMessagesAsync()
    {
        using var db = new MailDbContext();
        // La consulta se compone aquí (lee el estado de la vista) pero se ejecuta en segundo plano:
        // Microsoft.Data.Sqlite es síncrono aunque se llame con async y bloquearía la interfaz en carpetas grandes.
        int take = PageSize * _pageCount;
        bool conversations = SettingsService.Current.Conversations && SearchQuery == null;
        // Gmail repite el mismo mensaje en varias carpetas: en búsquedas, Destacados y Pospuestos se piden de más y se quitan los repetidos.
        bool distinct = SearchQuery != null || SelectedFolderNav?.Kind is NavKind.Starred or NavKind.Snoozed;
        var query = BuildQuery(db).OrderByDescending(m => m.DateTicks).Take(distinct ? take * 3 : take)
            .Select(m => new MailMessage
            {
                Id = m.Id, AccountId = m.AccountId, FolderId = m.FolderId, Uid = m.Uid, MessageId = m.MessageId,
                ThreadKey = m.ThreadKey, Subject = m.Subject, FromName = m.FromName, FromAddress = m.FromAddress,
                To = m.To, Cc = m.Cc, ReplyTo = m.ReplyTo, Date = m.Date, DateTicks = m.DateTicks, Preview = m.Preview, IsRead = m.IsRead,
                IsFlagged = m.IsFlagged, HasAttachments = m.HasAttachments, BodyLoaded = m.BodyLoaded
            });
        var folders = _folders;
        return await Task.Run(() =>
        {
            var tags = db.Metas.AsNoTracking().Where(x => x.Tag != null).Select(x => new { x.AccountId, x.MessageId, x.Tag }).ToList()
                .ToDictionary(x => (x.AccountId, x.MessageId), x => x.Tag);
            IEnumerable<MailMessage> list = query.ToList();
            if (distinct)
                list = list.GroupBy(m => string.IsNullOrEmpty(m.MessageId) ? "#" + m.Id : m.AccountId + "|" + m.MessageId)
                           .Select(g => g.OrderBy(m => folders.GetValueOrDefault(m.FolderId)?.Kind == FolderKind.Inbox ? 0 : 1).First())
                           .OrderByDescending(m => m.DateTicks).Take(take);
            IEnumerable<List<MailMessage>> groups = conversations
                ? list.GroupBy(m => string.IsNullOrEmpty(m.ThreadKey) ? "#" + m.Id : m.AccountId + "|" + m.ThreadKey).Select(g => g.ToList())
                : list.Select(m => new List<MailMessage> { m });
            return groups.Select(g => new Row(g[0], g, tags.GetValueOrDefault((g[0].AccountId, g[0].MessageId)))).ToList();
        });
    }

    /// <summary>Toda la conversación de un mensaje, en cualquier carpeta y sin repetidos (más antiguo primero).</summary>
    public async Task<List<MailMessage>> ThreadOfAsync(MailMessage m)
    {
        if (string.IsNullOrEmpty(m.ThreadKey)) return new() { m };
        var skip = _folders.Values.Where(f => f.Kind is FolderKind.Trash or FolderKind.Spam or FolderKind.Drafts).Select(f => f.Id).ToList();
        return await Task.Run(() =>
        {
            using var db = new MailDbContext();
            return db.Messages.AsNoTracking().Where(x => x.AccountId == m.AccountId && x.ThreadKey == m.ThreadKey && (x.Id == m.Id || !skip.Contains(x.FolderId)))
                .OrderBy(x => x.DateTicks).Take(200)
                .Select(x => new MailMessage
                {
                    Id = x.Id, AccountId = x.AccountId, FolderId = x.FolderId, Uid = x.Uid, MessageId = x.MessageId, ThreadKey = x.ThreadKey,
                    Subject = x.Subject, FromName = x.FromName, FromAddress = x.FromAddress, To = x.To, Cc = x.Cc, ReplyTo = x.ReplyTo,
                    Date = x.Date, DateTicks = x.DateTicks, Preview = x.Preview, IsRead = x.IsRead, IsFlagged = x.IsFlagged, HasAttachments = x.HasAttachments
                }).ToList()
                .GroupBy(x => string.IsNullOrEmpty(x.MessageId) ? "#" + x.Id : x.MessageId)
                .Select(g => g.FirstOrDefault(x => x.Id == m.Id) ?? g.First()).ToList();
        });
    }

    /// <summary>Tipo de carpeta en la que está un mensaje (Papelera, Spam, Borradores…).</summary>
    public FolderKind KindOf(MailMessage m) => _folders.TryGetValue(m.FolderId, out var f) ? f.Kind : FolderKind.Other;

    /// <summary>El chip de cuenta solo aporta con varias cuentas en «Todas las bandejas» o en búsquedas.</summary>
    private bool ShowAccountChips => _accounts.Count > 1 && (SelectedAccountNav?.Kind != NavKind.AccountHeader || SearchQuery != null);

    private int _reloadVersion;

    public async Task ReloadMessagesAsync(bool scrollTop = false)
    {
        int version = ++_reloadVersion;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var rows = await QueryMessagesAsync();
        if (version != _reloadVersion) return; // llegó una recarga más reciente: se descarta este resultado
        if (sw.ElapsedMilliseconds > 250) App.Trace($"Lista lenta: {rows.Count} mensajes en {sw.ElapsedMilliseconds} ms ({ListTitle})");
        if (scrollTop)
        {
            Messages.Clear();
            foreach (var r in rows) Messages.Add(NewItem(r));
            ListReloaded?.Invoke();
        }
        else Reconcile(rows);
        IsListEmpty = Messages.Count == 0;
        UpdateListSubtitle();
    }

    /// <summary>Aplica la lista nueva sobre la actual sin perder la selección (y con animación en las altas).</summary>
    private MessageItem NewItem(Row r) => new(r.Model, _accounts.GetValueOrDefault(r.Model.AccountId), ShowAccountChips, r.Thread, r.Tag);

    private void Reconcile(List<Row> rows)
    {
        var wanted = rows.Select(r => r.Model.Id).ToHashSet();
        for (int i = Messages.Count - 1; i >= 0; i--)
            if (!wanted.Contains(Messages[i].Id)) Messages.RemoveAt(i);
        var existing = Messages.ToDictionary(m => m.Id);
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (existing.TryGetValue(r.Model.Id, out var item))
            {
                item.Update(r.Model, r.Thread, r.Tag);
                int idx = Messages.IndexOf(item);
                if (idx != i && i < Messages.Count) Messages.Move(idx, i);
            }
            else Messages.Insert(Math.Min(i, Messages.Count), NewItem(r));
        }
    }

    private void UpdateListSubtitle()
    {
        int unread = Messages.Count(m => !m.IsRead);
        var scope = SelectedAccountNav?.Kind == NavKind.AccountHeader ? SelectedAccountNav.Title : L.T("Todas las cuentas");
        ListSubtitle = Messages.Count == 0 ? scope
            : unread > 0 ? L.F($"{scope} · {unread} sin leer") : L.F($"{scope} · {Messages.Count} mensajes");
    }

    public async Task LoadMoreAsync()
    {
        _pageCount++;
        if (SearchQuery == null)
            foreach (var id in CurrentFolderIds())
                if (_folders.TryGetValue(id, out var f)) await SafeSync(f.AccountId, f.Id, 100);
        await ReloadMessagesAsync();
    }

    private bool ViewIncludesFolder(int accountId, int folderId)
    {
        if (SearchQuery != null) return true;
        if (SelectedFolderNav?.Kind == NavKind.Starred) return ScopeAccountIds().Contains(accountId);
        return CurrentFolderIds().Contains(folderId);
    }

    private void OnNewMessages(Account a, IReadOnlyList<MailMessage> msgs)
    {
        if (_accounts.TryGetValue(a.Id, out var acc)) NotificationService.ShowNewMail(acc, msgs);
        if (msgs.Count > 0 && ViewIncludesFolder(a.Id, msgs[0].FolderId)) _ = ReloadMessagesAsync();
    }

    private async void OnFolderChanged(int accountId, int folderId)
    {
        if (ViewIncludesFolder(accountId, folderId)) QueueReload();
        if (Current is not { } open || open.FolderId != folderId || Messages.Any(m => m.Id == open.Id)) return;
        bool exists = await Task.Run(() => { using var db = new MailDbContext(); return db.Messages.Any(m => m.Id == open.Id); });
        if (!exists && Current?.Id == open.Id) ClearReader(); // el mensaje abierto se borró o movió desde otro dispositivo
    }

    // ---------- Panel de lectura ----------

    public async Task OpenAsync(MessageItem item)
    {
        _bodyCts?.Cancel();
        _bodyCts = new CancellationTokenSource();
        var ct = _bodyCts.Token;
        CurrentItem = item;
        Current = item.Model;
        AllowRemoteImages = !SettingsService.Current.BlockRemoteImages;
        Attachments.Clear();
        BodyError = null;
        IsLoadingBody = true;
        bool loaded = false;
        bool wasReadOnOpen = item.IsRead;
        try
        {
            // En segundo plano: descargar, convertir imágenes incrustadas a base64 y guardar en la BD es trabajo pesado.
            var model = item.Model;
            var full = await Task.Run(() => MailService.LoadBodyAsync(model, ct), ct);
            if (ct.IsCancellationRequested) return;
            if (full == null) { BodyError = L.T("Este mensaje ya no está en el servidor."); return; }
            loaded = true;
            Current = full;
            if (!string.IsNullOrEmpty(full.AttachmentsJson))
                foreach (var a in JsonSerializer.Deserialize<List<AttachmentInfo>>(full.AttachmentsJson) ?? new())
                    Attachments.Add(new AttachmentItem { Info = a });
            BodyReady?.Invoke(full);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return; // el usuario abrió otro mensaje: no es un error
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            BodyError = L.T("No se pudo descargar el mensaje: ") + MailConnection.Friendly(ex);
        }
        finally { if (!ct.IsCancellationRequested) IsLoadingBody = false; }

        // Marcar como leído solo si se pudo mostrar y el usuario no lo cambió mientras cargaba (tecla U).
        if (!ct.IsCancellationRequested && loaded && !item.IsRead && item.IsRead == wasReadOnOpen)
        {
            item.IsRead = true;
            await MailService.SetReadAsync(item.Thread, true);
            UpdateListSubtitle();
        }
    }

    public void ClearReader()
    {
        _bodyCts?.Cancel();
        Current = null;
        CurrentItem = null;
        Attachments.Clear();
        BodyError = null;
        IsLoadingBody = false;
    }

    /// <summary>Abre un mensaje concreto (clic en una notificación): va a su cuenta y carpeta.</summary>
    public async Task OpenByIdAsync(long id)
    {
        var item = Messages.FirstOrDefault(m => m.Id == id);
        if (item == null)
        {
            using var db = new MailDbContext();
            var m = await db.Messages.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (m == null) return;
            SearchQuery = null;
            var acc = AccountItems.FirstOrDefault(a => a.AccountId == m.AccountId && a.IsAccount);
            if (acc != null) SelectedAccountNav = acc;
            if (_folders.TryGetValue(m.FolderId, out var f))
                SelectedFolderNav = FolderItems.FirstOrDefault(n => n.FolderId == f.Id)
                                    ?? FolderItems.FirstOrDefault(n => n.FolderId == 0 && n.FolderKind == f.Kind) ?? SelectedFolderNav;
            await ReloadMessagesAsync(scrollTop: true);
            item = Messages.FirstOrDefault(x => x.Id == id) ?? new MessageItem(m, _accounts.GetValueOrDefault(m.AccountId), ShowAccountChips);
        }
        await OpenAsync(item);
    }

    // ---------- Acciones ----------

    private static List<MailMessage> Models(IEnumerable<MessageItem> items) => items.SelectMany(i => i.Thread).DistinctBy(m => m.Id).ToList();

    public async Task SetReadAsync(IList<MessageItem> items, bool read)
    {
        foreach (var i in items) i.IsRead = read;
        await MailService.SetReadAsync(Models(items), read);
        UpdateListSubtitle();
    }

    public async Task ToggleFlagAsync(IList<MessageItem> items)
    {
        bool flag = items.Any(i => !i.IsFlagged);
        foreach (var i in items) i.IsFlagged = flag;
        await MailService.SetFlaggedAsync(Models(items), flag);
    }

    /// <summary>Hay una acción que se puede deshacer (texto, deshacer).</summary>
    public event Action<string, Action>? UndoAvailable;
    private readonly List<Deferred> _deferred = new();
    private sealed record Deferred(List<MailMessage> Models, Func<List<MailMessage>, Task> Action);

    /// <summary>
    /// Oculta los correos y ejecuta la acción pasados unos segundos. Hasta entonces no se toca nada, ni aquí ni en
    /// el servidor: deshacer es no hacerlo, y si la app se cerrara de golpe los correos seguirían en su sitio.
    /// </summary>
    private async Task DeferAsync(IList<MessageItem> items, string text, Func<List<MailMessage>, Task> action)
    {
        var d = new Deferred(Models(items), action);
        if (d.Models.Count == 0) return;
        foreach (var m in d.Models) _hidden.Add(m.Id);
        RemoveFromList(items);
        int secs = SettingsService.Current.UndoActionSeconds;
        if (secs <= 0) { await CommitAsync(d); return; }
        _deferred.Add(d);
        UndoAvailable?.Invoke(text, () =>
        {
            if (!_deferred.Remove(d)) return;
            foreach (var m in d.Models) _hidden.Remove(m.Id);
            _ = ReloadMessagesAsync();
        });
        _ = Task.Delay(TimeSpan.FromSeconds(secs)).ContinueWith(_ => _ui.TryEnqueue(async () => { if (_deferred.Remove(d)) await CommitAsync(d); }));
    }

    private async Task CommitAsync(Deferred d)
    {
        try { await d.Action(d.Models); }
        finally { foreach (var m in d.Models) _hidden.Remove(m.Id); }
        QueueReload();
    }

    /// <summary>Al salir: aplica ya lo que esperaba el «Deshacer».</summary>
    public async Task CommitDeferredAsync()
    {
        var all = _deferred.ToList();
        _deferred.Clear();
        foreach (var d in all) await CommitAsync(d);
    }

    public async Task<string?> MoveToKindAsync(IList<MessageItem> items, FolderKind kind)
    {
        bool Has(int acc) => _folders.Values.Any(f => f.AccountId == acc && (f.Kind == kind || kind == FolderKind.Archive && f.Kind == FolderKind.All));
        if (items.Any(i => !Has(i.Model.AccountId))) return L.T("Alguna cuenta no tiene esa carpeta.");
        int n = Models(items).Count;
        var where = KindTitle(kind);
        await DeferAsync(items, n == 1 ? L.F($"Movido a {where}") : L.F($"{n} mensajes movidos a {where}"), m => MailService.MoveToKindAsync(m, kind));
        return null;
    }

    public async Task MoveAsync(IList<MessageItem> items, MailFolder target)
    {
        var sameAccount = items.Where(i => i.Model.AccountId == target.AccountId).ToList();
        int n = Models(sameAccount).Count;
        await DeferAsync(sameAccount, n == 1 ? L.F($"Movido a {target.Title}") : L.F($"{n} mensajes movidos a {target.Title}"), m => MailService.MoveAsync(m, target));
    }

    /// <summary>Soltar mensajes sobre una carpeta de la navegación.</summary>
    public async Task DropOnAsync(IList<MessageItem> items, NavItem nav)
    {
        if (nav.Kind == NavKind.Starred) { foreach (var i in items) i.IsFlagged = true; await MailService.SetFlaggedAsync(Models(items), true); return; }
        if (nav.Kind != NavKind.Folder) return;
        if (nav.FolderId != 0) { await MoveAsync(items, _folders[nav.FolderId]); return; }
        await MoveToKindAsync(items, nav.FolderKind);
    }

    public Task DeleteAsync(IList<MessageItem> items)
    {
        int n = Models(items).Count;
        return DeferAsync(items, n == 1 ? L.T("Mensaje eliminado") : L.F($"{n} mensajes eliminados"), m => MailService.DeleteAsync(m));
    }

    public async Task SetTagAsync(IList<MessageItem> items, string? tag)
    {
        foreach (var i in items) i.Tag = tag;
        await MetaService.SetTagAsync(Models(items), tag);
    }

    public async Task SnoozeAsync(IList<MessageItem> items, DateTime? untilUtc)
    {
        RemoveFromList(items);
        await MetaService.SnoozeAsync(Models(items), untilUtc);
    }

    private void RemoveFromList(IEnumerable<MessageItem> items)
    {
        foreach (var i in items.ToList())
        {
            Messages.Remove(i);
            if (Current is { } c && i.Thread.Any(m => m.Id == c.Id)) ClearReader();
        }
        IsListEmpty = Messages.Count == 0;
        UpdateListSubtitle();
    }

    public IEnumerable<MailFolder> MoveTargets(int accountId) =>
        _folders.Values.Where(f => f.AccountId == accountId)
            .OrderBy(f => NavItem.Order(f.Kind)).ThenBy(f => f.Title, StringComparer.CurrentCultureIgnoreCase);

    // ---------- Estado de sincronización ----------

    private void UpdateSyncState()
    {
        var s = MailService.OverallState;
        IsSyncing = s == SyncState.Syncing;
        (SyncText, SyncGlyph) = s switch
        {
            SyncState.Syncing => (L.T("Sincronizando…"), ""),
            SyncState.Synced => (L.T("Sincronizado en tiempo real"), ""),
            SyncState.Offline => (L.T("Sin conexión"), ""),
            _ => (HasAccounts ? L.T("Conectando…") : L.T("Sin cuentas"), "")
        };
        UpdateAccountStates();
        TrayService.UpdateStatus();
    }

    private void UpdateAccountStates()
    {
        foreach (var h in AccountItems.Where(n => n.IsAccount))
        {
            var st = MailService.StateOf(h.AccountId);
            h.StateGlyph = st switch { SyncState.Offline => "", _ => "" };
            var err = MailService.LastError(h.AccountId);
            var acc = _accounts.GetValueOrDefault(h.AccountId);
            h.Subtitle = st == SyncState.Offline && err != null ? L.T("Sin conexión: ") + err
                : acc != null && !string.IsNullOrWhiteSpace(acc.Alias) ? acc.Email : "";
        }
    }
}
