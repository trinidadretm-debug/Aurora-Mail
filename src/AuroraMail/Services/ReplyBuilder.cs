using AuroraMail.Helpers;
using System.Net;
using AuroraMail.Models;

namespace AuroraMail.Services;

/// <summary>Prepara borradores de Responder / Responder a todos / Reenviar con la cita del original.</summary>
public static class ReplyBuilder
{
    public enum Mode { Reply, ReplyAll, Forward }

    public static Draft Create(MailMessage m, Mode mode, Account account)
    {
        var d = new Draft { AccountId = m.AccountId, ReplyToMessageId = mode == Mode.Forward ? null : m.Id };
        string subj = m.Subject;
        if (mode == Mode.Forward)
            d.Subject = subj.StartsWith("RV:", StringComparison.OrdinalIgnoreCase) || subj.StartsWith("Fwd:", StringComparison.OrdinalIgnoreCase) ? subj : L.T("RV: ") + subj;
        else
        {
            d.Subject = subj.StartsWith("RE:", StringComparison.OrdinalIgnoreCase) ? subj : "RE: " + subj;
            d.To = string.IsNullOrEmpty(m.ReplyTo) ? m.FromAddress : m.ReplyTo;
            if (mode == Mode.ReplyAll)
            {
                // Se separan con el analizador de direcciones: «"Pérez, Ana" <ana@x.com>» lleva una coma dentro.
                var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { account.Email, d.To };
                var others = OutboxService.ParseRecipients(m.To).Ok.Concat(OutboxService.ParseRecipients(m.Cc).Ok)
                    .Where(x => skip.Add(x.Address));
                d.Cc = string.Join(", ", others.Select(x => x.ToString()));
            }
            d.InReplyTo = m.MessageId;
            d.References = string.Join(' ', new[] { m.ThreadKey, m.MessageId }.Where(x => !string.IsNullOrEmpty(x)).Distinct()
                .Select(x => x.StartsWith('<') ? x : $"<{x}>"));
            if (!string.IsNullOrEmpty(d.InReplyTo) && !d.InReplyTo.StartsWith('<')) d.InReplyTo = $"<{d.InReplyTo}>";
        }

        string header = mode == Mode.Forward
            ? L.F($"<p>---------- Mensaje reenviado ----------<br>De: {Enc(m.FromName)} &lt;{Enc(m.FromAddress)}&gt;<br>Fecha: {m.Date.LocalDateTime:f}<br>Asunto: {Enc(m.Subject)}<br>Para: {Enc(m.To)}</p>")
            : L.F($"<p>El {m.Date.LocalDateTime:f}, {Enc(m.FromName)} &lt;{Enc(m.FromAddress)}&gt; escribió:</p>");
        string original = m.BodyHtml ?? $"<pre>{Enc(m.BodyText ?? m.Preview)}</pre>";
        string signature = ""; // por defecto sin firma: se elige en Redactar con el selector «Firma»
        d.Html = $"<p><br></p>{signature}<div>{header}<blockquote style=\"margin:0 0 0 .8ex;border-left:2px solid #8B9CFF;padding-left:1ex\">{original}</blockquote></div>";
        return d;
    }

    /// <summary>Respuesta rápida (desde la notificación o el pie del mensaje): texto plano + cita corta.</summary>
    public static Draft QuickReply(MailMessage m, string text)
    {
        var account = OutboxService.GetAccount(m.AccountId);
        var d = Create(m, Mode.Reply, account);
        // Respuesta rápida (notificación / pie del mensaje): sin firma, igual que el valor por defecto de Redactar.
        d.Text = text;
        d.Html = $"<p>{Enc(text).Replace("\n", "<br>")}</p>" +
                 L.F($"<p>El {m.Date.LocalDateTime:f}, {Enc(m.FromName)} escribió:</p><blockquote style=\"border-left:2px solid #8B9CFF;padding-left:1ex\">{Enc(m.Preview)}…</blockquote>");
        return d;
    }

    private static string Enc(string? s) => WebUtility.HtmlEncode(s ?? "");
}
