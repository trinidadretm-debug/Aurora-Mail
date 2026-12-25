using AuroraMail.Helpers;
using AuroraMail.Models;
using AuroraMail.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;

namespace AuroraMail.ViewModels;

public enum NavKind { Unified, Starred, AccountHeader, Folder, Snoozed }

/// <summary>Elemento del panel de navegación (bandeja unificada, cabecera de cuenta o carpeta).</summary>
public partial class NavItem : ObservableObject
{
    public NavKind Kind { get; init; }
    public int AccountId { get; init; }
    public int FolderId { get; init; }
    public FolderKind FolderKind { get; init; }
    public string AccountColor { get; init; } = "#8B9CFF";

    [ObservableProperty] private string _title = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ToolTip))] private string _subtitle = "";
    [ObservableProperty] private string _glyph = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(UnreadText), nameof(UnreadVisibility))] private int _unread;
    [ObservableProperty] private string _stateGlyph = "";

    public string Key => $"{Kind}:{AccountId}:{FolderId}:{(int)FolderKind}";
    /// <summary>Fila de cuenta (punto de color) frente a "Todas las bandejas"/carpetas (icono).</summary>
    public bool IsAccount => Kind == NavKind.AccountHeader;
    public string UnreadText => Unread > 999 ? "999+" : Unread.ToString();
    public Visibility UnreadVisibility => Unread > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DotVisibility => IsAccount ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GlyphVisibility => IsAccount ? Visibility.Collapsed : Visibility.Visible;
    public SolidColorBrush AccountBrush => ThemeService.Brush(AccountColor);
    public string ToolTip => string.IsNullOrEmpty(Subtitle) ? Title : $"{Title}\n{Subtitle}";

    /// <summary>Lo que anuncian los lectores de pantalla para este elemento.</summary>
    public override string ToString() => Unread > 0 ? L.F($"{Title}, {Unread} sin leer") : Title;

    // ---------- Icono de color con estilo 3D (degradado + brillo + sombra en la plantilla) ----------

    /// <summary>Colores (arriba, abajo) del degradado del icono según el tipo de carpeta.</summary>
    private (string Top, string Bottom) IconColors => Kind switch
    {
        NavKind.Unified => ("#8E9BFF", "#4F5BD5"),
        NavKind.Starred => ("#FFE082", "#F59E0B"),
        NavKind.Snoozed => ("#80DEEA", "#0891B2"),
        NavKind.AccountHeader => (Shade(AccountColor, 0.35), Shade(AccountColor, -0.25)),
        _ => FolderKind switch
        {
            FolderKind.Inbox => ("#64B5F6", "#1E6FD9"),
            FolderKind.Flagged => ("#FFE082", "#F59E0B"),
            FolderKind.Sent => ("#69E2A0", "#16A34A"),
            FolderKind.Drafts => ("#FFC27A", "#F2711C"),
            FolderKind.Spam => ("#FF8A80", "#DC2626"),
            FolderKind.Trash => ("#B8C4CE", "#5F7381"),
            FolderKind.All => ("#D59BE6", "#8E24AA"),
            _ => LabelColors[Math.Abs(StableHash(Title)) % LabelColors.Length] // etiquetas propias: color estable por nombre
        }
    };

    private static readonly (string, string)[] LabelColors =
    {
        ("#5EE0D0", "#0F9488"), ("#F9A8D4", "#DB2777"), ("#A5B4FC", "#4F46E5"), ("#BEF264", "#65A30D"),
        ("#7DD3FC", "#0284C7"), ("#FCA5A5", "#E11D48"), ("#FDBA74", "#C2410C"), ("#C4B5FD", "#7C3AED")
    };

    private static int StableHash(string s)
    {
        int h = 17;
        foreach (var c in s.ToLowerInvariant()) h = unchecked(h * 31 + c);
        return h;
    }

    private static string Shade(string hex, double amount)
    {
        var c = ThemeService.ToColor(hex);
        byte F(byte v) => (byte)Math.Clamp(amount >= 0 ? v + (255 - v) * amount : v * (1 + amount), 0, 255);
        return $"#{F(c.R):X2}{F(c.G):X2}{F(c.B):X2}";
    }

    private LinearGradientBrush? _iconBrush;
    public Brush IconBrush => _iconBrush ??= new LinearGradientBrush
    {
        StartPoint = new Windows.Foundation.Point(0, 0),
        EndPoint = new Windows.Foundation.Point(0.4, 1),
        GradientStops =
        {
            new GradientStop { Color = ThemeService.ToColor(IconColors.Top), Offset = 0 },
            new GradientStop { Color = ThemeService.ToColor(IconColors.Bottom), Offset = 1 }
        }
    };

    /// <summary>Cuentas: esfera (círculo); carpetas: cuadrado redondeado.</summary>
    public CornerRadius IconCorner => IsAccount ? new CornerRadius(13) : new CornerRadius(8);
    public CornerRadius GlossCorner => IsAccount ? new CornerRadius(11, 11, 6, 6) : new CornerRadius(7, 7, 4, 4);
    public string AccountInitial => string.IsNullOrWhiteSpace(Title) ? "?" : Title.Trim()[..1].ToUpperInvariant();

    public static string GlyphFor(FolderKind k) => k switch
    {
        FolderKind.Inbox => "",
        FolderKind.Sent => "",
        FolderKind.Drafts => "",
        FolderKind.Archive => "",
        FolderKind.Spam => "",
        FolderKind.Trash => "",
        FolderKind.Flagged => "",
        FolderKind.All => "",
        _ => ""
    };

    public static int Order(FolderKind k) => k switch
    {
        FolderKind.Inbox => 0, FolderKind.Flagged => 1, FolderKind.Sent => 2, FolderKind.Drafts => 3,
        FolderKind.Archive => 4, FolderKind.All => 5, FolderKind.Spam => 6, FolderKind.Trash => 7, _ => 10
    };
}

/// <summary>Fila de la lista de mensajes.</summary>
public partial class MessageItem : ObservableObject
{
    public MailMessage Model { get; private set; }
    public string AccountColor { get; }
    public string AccountName { get; }
    /// <summary>Correos que representa la fila: uno, o toda la conversación (el primero es el más reciente).</summary>
    public IReadOnlyList<MailMessage> Thread { get; private set; }

    public MessageItem(MailMessage m, Account? account, bool showAccount = true, IReadOnlyList<MailMessage>? thread = null, string? tag = null)
    {
        Model = m;
        Thread = thread ?? new[] { m };
        _tag = tag;
        AccountChipVisibility = showAccount ? Visibility.Visible : Visibility.Collapsed;
        AccountColor = account?.ColorHex ?? "#8B9CFF";
        AccountName = account == null ? "" : (string.IsNullOrWhiteSpace(account.Alias) ? account.Email : account.Alias);
        _isRead = Thread.All(x => x.IsRead);
        _isFlagged = Thread.Any(x => x.IsFlagged);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SenderWeight), nameof(SubjectWeight), nameof(UnreadDotVisibility), nameof(ReadVisibility),
                              nameof(TextOpacity), nameof(PreviewOpacity), nameof(AvatarOpacity))]
    private bool _isRead;

    /// <summary>Chip con la cuenta: solo cuando hay varias cuentas en la vista (si no, quita sitio a la vista previa).</summary>
    public Visibility AccountChipVisibility { get; }
    public Visibility ReadVisibility => IsRead ? Visibility.Visible : Visibility.Collapsed;
    // Leídos atenuados; no leídos con contraste completo (junto con el fondo teñido y la barra de acento).
    public double TextOpacity => IsRead ? 0.64 : 1.0;
    public double PreviewOpacity => IsRead ? 0.72 : 1.0;
    public double AvatarOpacity => IsRead ? 0.8 : 1.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StarGlyph), nameof(StarBrush))]
    private bool _isFlagged;

    /// <summary>Etiqueta de color.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TagVisibility), nameof(TagBrush), nameof(TagText))]
    private string? _tag;
    public string TagText => L.T(Tag ?? "");
    public Visibility TagVisibility => string.IsNullOrEmpty(Tag) ? Visibility.Collapsed : Visibility.Visible;
    public SolidColorBrush TagBrush => ThemeService.Brush(MetaService.Tags.FirstOrDefault(t => t.Name == Tag).Color ?? "#9AA0A6");

    public string ThreadText => Thread.Count > 1 ? Thread.Count.ToString() : "";
    public Visibility ThreadVisibility => Thread.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

    private bool _updating;
    partial void OnIsReadChanged(bool value) { if (!_updating) foreach (var m in Thread) m.IsRead = value; }
    partial void OnIsFlaggedChanged(bool value) { if (!_updating) foreach (var m in Thread) m.IsFlagged = value; }

    public void Update(MailMessage m, IReadOnlyList<MailMessage> thread, string? tag)
    {
        bool previewChanged = m.Preview != Model.Preview;
        Model = m;
        if (previewChanged) { _preview = null; OnPropertyChanged(nameof(Preview)); }
        bool countChanged = Thread.Count != thread.Count;
        Thread = thread;
        _updating = true;
        IsRead = thread.All(x => x.IsRead);
        IsFlagged = thread.Any(x => x.IsFlagged);
        _updating = false;
        Tag = tag;
        if (countChanged) { OnPropertyChanged(nameof(ThreadText)); OnPropertyChanged(nameof(ThreadVisibility)); }
    }

    public long Id => Model.Id;

    /// <summary>Lo que anuncian los lectores de pantalla para esta fila.</summary>
    public override string ToString() =>
        $"{(IsRead ? "" : L.T("No leído, "))}{Sender}, {Subject}, {TimeText}{(Model.HasAttachments ? L.T(", con adjunto") : "")}{(IsFlagged ? L.T(", destacado") : "")}";
    public string Sender => string.IsNullOrWhiteSpace(Model.FromName) ? Model.FromAddress : Model.FromName;
    public string Subject => L.Subject(Model.Subject);
    // Limpia también las vistas previas ya guardadas en caché con HTML.
    private string? _preview;
    public string Preview => _preview ??= TextUtil.CleanPreview(Model.Preview);
    public string Initials => AvatarHelper.Initials(Model.FromName, Model.FromAddress);
    public SolidColorBrush AvatarBrush => ThemeService.Brush(AvatarHelper.ColorFor(Model.FromAddress));
    public SolidColorBrush AccountBrush => ThemeService.Brush(AccountColor);
    public FontWeight SenderWeight => IsRead ? FontWeights.Normal : FontWeights.Bold;
    public FontWeight SubjectWeight => IsRead ? FontWeights.Normal : FontWeights.SemiBold;
    public Visibility UnreadDotVisibility => IsRead ? Visibility.Collapsed : Visibility.Visible;
    public Visibility AttachmentVisibility => Model.HasAttachments ? Visibility.Visible : Visibility.Collapsed;
    public string StarGlyph => IsFlagged ? "" : "";
    public Brush StarBrush => IsFlagged
        ? (Brush)ThemeService.Resource("AuroraStarBrush")
        : (Brush)ThemeService.Resource("AuroraTextSecondaryBrush");

    public string TimeText
    {
        get
        {
            var d = Model.Date.LocalDateTime;
            var now = DateTime.Now;
            if (d.Date == now.Date) return d.ToString("HH:mm");
            if (d.Date == now.Date.AddDays(-1)) return L.T("Ayer");
            if (d > now.AddDays(-6)) return d.ToString("ddd");
            return d.Year == now.Year ? d.ToString("d MMM") : d.ToString("d/M/yy");
        }
    }
}

public class AttachmentItem
{
    public required AttachmentInfo Info { get; init; }
    public string Name => Info.FileName;
    public string SizeText => Info.Size switch
    {
        <= 0 => "",
        < 1024 => $"{Info.Size} B",
        < 1048576 => $"{Info.Size / 1024.0:0} KB",
        _ => $"{Info.Size / 1048576.0:0.0} MB"
    };
    public string Glyph => Info.ContentType.StartsWith("image") ? ""
        : Info.ContentType.Contains("pdf") ? "" : "";
}
