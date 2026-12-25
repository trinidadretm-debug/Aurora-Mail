using AuroraMail.Helpers;
using AuroraMail.Data;
using AuroraMail.Models;
using MailKit;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace AuroraMail.Services;

/// <summary>Reglas para correos nuevos y clasificación Principal / Social / Promociones.</summary>
public static class MailRules
{
    private static readonly string[] SocialDomains =
    {
        "facebookmail.com", "facebook.com", "instagram.com", "linkedin.com", "twitter.com", "x.com", "tiktok.com", "youtube.com",
        "pinterest.com", "reddit.com", "redditmail.com", "discord.com", "snapchat.com", "whatsapp.com", "telegram.org", "threads.net", "quora.com"
    };

    public static int Classify(string from, HeaderList? headers)
    {
        var at = from.LastIndexOf('@');
        var domain = at < 0 ? "" : from[(at + 1)..].ToLowerInvariant();
        if (SocialDomains.Any(d => domain == d || domain.EndsWith("." + d))) return 1;
        bool bulk = headers != null && (headers.Contains(HeaderId.ListUnsubscribe) ||
                    headers[HeaderId.Precedence] is { } p && (p.Contains("bulk", StringComparison.OrdinalIgnoreCase) || p.Contains("list", StringComparison.OrdinalIgnoreCase)));
        return bulk ? 2 : 0;
    }

    public static bool Matches(MailRule r, MailMessage m)
    {
        if (!r.Enabled || r.AccountId != 0 && r.AccountId != m.AccountId) return false;
        if (string.IsNullOrWhiteSpace(r.FromContains) && string.IsNullOrWhiteSpace(r.SubjectContains) && !r.OnlyWithAttachments) return false; // sin condiciones no se aplica a todo
        static bool Any(string list, string text) => list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(x => text.Contains(x, StringComparison.CurrentCultureIgnoreCase));
        if (!string.IsNullOrWhiteSpace(r.FromContains) && !Any(r.FromContains, m.FromName + " " + m.FromAddress)) return false;
        if (!string.IsNullOrWhiteSpace(r.SubjectContains) && !Any(r.SubjectContains, m.Subject)) return false;
        return !r.OnlyWithAttachments || m.HasAttachments;
    }

    /// <summary>Aplica las reglas a los correos recién llegados. Devuelve los que siguen en Recibidos (para notificar).</summary>
    public static async Task<List<MailMessage>> ApplyAsync(IReadOnlyList<MailMessage> fresh)
    {
        List<MailRule> rules;
        using (var db = new MailDbContext()) rules = await db.Rules.AsNoTracking().Where(r => r.Enabled).OrderBy(r => r.Id).ToListAsync();
        var keep = new List<MailMessage>();
        foreach (var m in fresh)
        {
            bool gone = false;
            foreach (var r in rules.Where(r => Matches(r, m)))
            {
                try
                {
                    switch (r.Action)
                    {
                        case RuleAction.MarkRead: await MailService.SetReadAsync(new[] { m }, true); break;
                        case RuleAction.Flag: await MailService.SetFlaggedAsync(new[] { m }, true); break;
                        case RuleAction.Tag: await MetaService.SetTagAsync(new[] { m }, r.Argument); break;
                        case RuleAction.Trash: gone = await MailService.MoveToKindAsync(new[] { m }, FolderKind.Trash); break;
                        case RuleAction.Move:
                            using (var db = new MailDbContext())
                                if (await db.Folders.AsNoTracking().FirstOrDefaultAsync(f => f.AccountId == m.AccountId && f.FullName == r.Argument) is { } target)
                                {
                                    await MailService.MoveAsync(new[] { m }, target);
                                    gone = true;
                                }
                            break;
                    }
                }
                catch (Exception ex) { App.Log(ex); }
                if (gone) break;
            }
            if (!gone && !m.IsRead) keep.Add(m);
        }
        return keep;
    }
}

/// <summary>Posponer y etiquetas de color: datos locales ligados al Message-ID del correo.</summary>
public static class MetaService
{
    public static readonly (string Name, string Color)[] Tags =
    {
        ("Urgente", "#F28B82"), ("Cliente", "#5B8DEF"), ("Factura", "#81C995"), ("Pendiente", "#FDD663"), ("Personal", "#C58AF9")
    };

    /// <summary>Cambió una etiqueta o un correo volvió de estar pospuesto.</summary>
    public static event Action? Changed;

    public static Task SetTagAsync(IEnumerable<MailMessage> msgs, string? tag) => EditAsync(msgs, m => m.Tag = string.IsNullOrEmpty(tag) ? null : tag);
    public static Task SnoozeAsync(IEnumerable<MailMessage> msgs, DateTime? untilUtc) => EditAsync(msgs, m => m.SnoozedUntilUtc = untilUtc);

    private static async Task EditAsync(IEnumerable<MailMessage> msgs, Action<MessageMeta> edit)
    {
        var list = msgs.Where(m => !string.IsNullOrEmpty(m.MessageId)).ToList();
        await Task.Run(async () =>
        {
            using var db = new MailDbContext();
            foreach (var g in list.GroupBy(m => (m.AccountId, m.MessageId)))
            {
                var row = await db.Metas.FirstOrDefaultAsync(x => x.AccountId == g.Key.AccountId && x.MessageId == g.Key.MessageId);
                if (row == null) db.Metas.Add(row = new MessageMeta { AccountId = g.Key.AccountId, MessageId = g.Key.MessageId });
                edit(row);
                if (row.Tag == null && row.SnoozedUntilUtc == null) { if (row.Id != 0) db.Metas.Remove(row); else db.Entry(row).State = EntityState.Detached; }
            }
            await db.SaveChangesAsync();
        });
        Changed?.Invoke();
    }

    /// <summary>Cada 30 s: correos pospuestos que vuelven, respuestas que no llegaron y avisos del calendario.</summary>
    public static void StartReminders()
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try { await TickAsync(); } catch (Exception ex) { App.Log(ex); }
                await Task.Delay(TimeSpan.FromSeconds(30));
            }
        });
    }

    internal static async Task TickAsync()
    {
        var now = DateTime.UtcNow;
        using var db = new MailDbContext();
        bool changed = false;
        foreach (var s in await db.Metas.Where(m => m.SnoozedUntilUtc != null && m.SnoozedUntilUtc <= now).ToListAsync())
        {
            var msg = await db.Messages.AsNoTracking().Where(m => m.AccountId == s.AccountId && m.MessageId == s.MessageId).FirstOrDefaultAsync();
            s.SnoozedUntilUtc = null;
            if (s.Tag == null) db.Metas.Remove(s);
            changed = true;
            if (msg != null) NotificationService.ShowReminder(L.T("Vuelve un correo pospuesto"), $"{msg.FromName}: {msg.Subject}", msg.Id);
        }
        foreach (var f in await db.FollowUps.Where(f => f.DueUtc <= now).ToListAsync())
        {
            var own = (await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == f.AccountId))?.Email ?? "";
            var sentTicks = f.SentUtc.Ticks;
            bool answered = await db.Messages.AnyAsync(m => m.AccountId == f.AccountId && m.DateTicks > sentTicks && m.FromAddress.ToLower() != own.ToLower() &&
                                                          (m.ThreadKey == f.ThreadKey || m.ThreadKey == f.MessageId));
            var sent = answered ? null : await db.Messages.AsNoTracking().FirstOrDefaultAsync(m => m.AccountId == f.AccountId && m.MessageId == f.MessageId);
            db.FollowUps.Remove(f);
            if (!answered) NotificationService.ShowReminder(L.T("Aún no te han respondido"), $"{f.Subject} · {f.To}", sent?.Id ?? 0);
        }
        foreach (var e in await db.Events.Where(e => !e.Notified && e.ReminderMinutes >= 0 && e.EndUtc > now).ToListAsync())
        {
            if (e.StartUtc.AddMinutes(-e.ReminderMinutes) > now) continue;
            e.Notified = true;
            NotificationService.ShowReminder(e.Title, $"{DateTime.SpecifyKind(e.StartUtc, DateTimeKind.Utc).ToLocalTime():ddd d MMM, HH:mm}{(e.Location.Length > 0 ? " · " + e.Location : "")}", 0);
        }
        await db.SaveChangesAsync();
        if (changed) Changed?.Invoke();
    }
}
