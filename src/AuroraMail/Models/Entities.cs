using AuroraMail.Helpers;
using System.ComponentModel.DataAnnotations;

namespace AuroraMail.Models;

/// <summary>Seguridad de la conexión con el servidor.</summary>
public enum SecurityMode { SslTls = 0, StartTls = 1, None = 2, Auto = 3 }

/// <summary>Método de autenticación de la cuenta.</summary>
public enum AuthKind { Password = 0, OAuthGoogle = 1, OAuthMicrosoft = 2 }

/// <summary>Tipo de carpeta (las especiales se detectan por atributos IMAP).</summary>
public enum FolderKind { Inbox = 0, Sent = 1, Drafts = 2, Archive = 3, Spam = 4, Trash = 5, Flagged = 6, All = 7, Other = 99 }

/// <summary>Cuenta de correo configurada. Las contraseñas/tokens NO se guardan aquí (ver CredentialService).</summary>
public class Account
{
    public int Id { get; set; }
    [MaxLength(200)] public string DisplayName { get; set; } = "";
    [MaxLength(320)] public string Email { get; set; } = "";
    [MaxLength(60)] public string Alias { get; set; } = "";
    [MaxLength(40)] public string Provider { get; set; } = "other";
    [MaxLength(9)] public string ColorHex { get; set; } = "#8B9CFF";
    public AuthKind Auth { get; set; }
    public string UserName { get; set; } = "";
    public string ImapHost { get; set; } = "";
    public int ImapPort { get; set; } = 993;
    public SecurityMode ImapSecurity { get; set; } = SecurityMode.SslTls;
    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; } = 587;
    public SecurityMode SmtpSecurity { get; set; } = SecurityMode.StartTls;
    public string SmtpUserName { get; set; } = "";
    public string? Signature { get; set; }
    /// <summary>Logo de la firma (PNG ya redimensionado en %LocalAppData%\AuroraMail\logos).</summary>
    public string? SignatureLogoPath { get; set; }
    /// <summary>Ancho con el que se muestra el logo en la firma, en píxeles.</summary>
    public int SignatureLogoWidth { get; set; } = 160;
    /// <summary>"simple" (texto libre) o "pro" (plantilla con nombre de empresa, iconos y enlaces).</summary>
    public string SignatureStyle { get; set; } = "simple";
    /// <summary>Datos de la firma profesional (JSON de <see cref="SignatureTemplate"/>).</summary>
    public string? SignatureTemplateJson { get; set; }
    public bool IncludeInUnified { get; set; } = true;
    public bool NotificationsEnabled { get; set; } = true;
    public int SortOrder { get; set; }
    public DateTime? LastSyncUtc { get; set; }
}

public partial class MailFolder
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public string FullName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public FolderKind Kind { get; set; } = FolderKind.Other;
    public int UnreadCount { get; set; }
    public int TotalCount { get; set; }
    public uint UidValidity { get; set; }
    public uint HighestUid { get; set; }
    public bool NotificationsEnabled { get; set; }
}

public class MailMessage
{
    public long Id { get; set; }
    public int AccountId { get; set; }
    public int FolderId { get; set; }
    public uint Uid { get; set; }
    public string MessageId { get; set; } = "";
    public string ThreadKey { get; set; } = "";
    public string Subject { get; set; } = "";
    public string FromName { get; set; } = "";
    public string FromAddress { get; set; } = "";
    public string To { get; set; } = "";
    public string Cc { get; set; } = "";
    public string ReplyTo { get; set; } = "";
    public DateTimeOffset Date { get; set; }
    /// <summary>Fecha en ticks UTC: SQLite sí puede ordenar por este valor (por DateTimeOffset no).</summary>
    public long DateTicks { get; set; }
    /// <summary>Pestaña: -1 sin clasificar, 0 Principal, 1 Social, 2 Promociones.</summary>
    public int Category { get; set; } = -1;
    /// <summary>Traído por una búsqueda en el servidor: no cuenta para saber hasta dónde llega el historial.</summary>
    public bool Sparse { get; set; }
    public string Preview { get; set; } = "";
    public bool IsRead { get; set; }
    public bool IsFlagged { get; set; }
    public bool HasAttachments { get; set; }
    public bool BodyLoaded { get; set; }
    public string? BodyHtml { get; set; }
    public string? BodyText { get; set; }
    /// <summary>JSON con la lista de adjuntos (nombre, tamaño, índice).</summary>
    public string? AttachmentsJson { get; set; }
}

/// <summary>Acción hecha sin conexión que se envía al servidor al reconectar.</summary>
public class PendingAction
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public string FolderFullName { get; set; } = "";
    public uint Uid { get; set; }
    public MailActionKind Kind { get; set; }
    public string? Argument { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public int Attempts { get; set; }
}

public partial class MailFolder
{
    /// <summary>Nombre para mostrar en el idioma de la app (en la base de datos va en español).</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string Title => Kind == FolderKind.Other ? DisplayName : Helpers.L.T(DisplayName);
}

/// <summary>Datos locales de un correo (posponer, etiqueta de color). Sobreviven al vaciado de la caché.</summary>
public class MessageMeta
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public string MessageId { get; set; } = "";
    public DateTime? SnoozedUntilUtc { get; set; }
    public string? Tag { get; set; }
}

public enum RuleAction { Move = 0, MarkRead = 1, Flag = 2, Trash = 3, Tag = 4 }

/// <summary>Regla que se aplica a los correos nuevos de Recibidos.</summary>
public class MailRule
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>0 = todas las cuentas.</summary>
    public int AccountId { get; set; }
    public string FromContains { get; set; } = "";
    public string SubjectContains { get; set; } = "";
    public bool OnlyWithAttachments { get; set; }
    public RuleAction Action { get; set; }
    /// <summary>Carpeta de destino (Move) o etiqueta (Tag).</summary>
    public string Argument { get; set; } = "";
}

public class MailTemplate
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
}

/// <summary>«Avísame si no responden»: recordatorio de un correo enviado.</summary>
public class FollowUp
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public string MessageId { get; set; } = "";
    public string ThreadKey { get; set; } = "";
    public string Subject { get; set; } = "";
    public string To { get; set; } = "";
    public DateTime SentUtc { get; set; }
    public DateTime DueUtc { get; set; }
}

public class Contact
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Company { get; set; } = "";
    public string Notes { get; set; } = "";
}

public class CalendarEvent
{
    public int Id { get; set; }
    /// <summary>UID del .ics (invitaciones); vacío en eventos creados a mano.</summary>
    public string Uid { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public string Location { get; set; } = "";
    public string Notes { get; set; } = "";
    /// <summary>Minutos antes para avisar; -1 = sin aviso.</summary>
    public int ReminderMinutes { get; set; } = 15;
    public bool Notified { get; set; }
}

public enum MailActionKind { MarkRead, MarkUnread, Flag, Unflag, Move, Delete }

/// <summary>Adjunto de un mensaje. V = versión de la detección (2 = incluye documentos "en línea").</summary>
public record AttachmentInfo(int Index, string FileName, long Size, string ContentType, int V = 0);

/// <summary>Firma profesional: empresa en dos colores, subtítulo, datos de contacto con iconos.</summary>
public class SignatureTemplate
{
    public string NamePart1 { get; set; } = "";
    public string NamePart1Color { get; set; } = "#D92B2B";
    public string NamePart2 { get; set; } = "";
    public string NamePart2Color { get; set; } = "#1A86C7";
    public string Subtitle { get; set; } = "";
    /// <summary>Color de las líneas, del subtítulo y de los enlaces.</summary>
    public string AccentColor { get; set; } = "#1A86C7";
    public string Phone { get; set; } = "";
    public string WhatsApp { get; set; } = "";
    public string EmailPrimary { get; set; } = "";
    public string EmailSecondary { get; set; } = "";
    public string Address { get; set; } = "";
    public string Website { get; set; } = "";
}
