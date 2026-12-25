using AuroraMail.Helpers;
using System.Globalization;
using AuroraMail.Data;
using AuroraMail.Models;
using Microsoft.EntityFrameworkCore;

namespace AuroraMail.Services;

/// <summary>Lee los eventos de un archivo .ics (invitaciones).</summary>
public static class IcsParser
{
    public static List<CalendarEvent> Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace("\n ", "").Replace("\n\t", "").Split('\n'); // une las líneas plegadas
        var list = new List<CalendarEvent>();
        CalendarEvent? e = null;
        TimeSpan? duration = null;
        int nested = 0;
        foreach (var line in lines)
        {
            var colon = Colon(line);
            if (colon < 0) continue;
            var head = line[..colon]; var value = line[(colon + 1)..].Trim();
            var name = head.Split(';')[0].ToUpperInvariant();
            if (name == "BEGIN") { if (value == "VEVENT") { e = new CalendarEvent(); duration = null; nested = 0; } else if (e != null) nested++; continue; }
            if (name == "END")
            {
                if (value != "VEVENT") { if (nested > 0) nested--; continue; }
                if (e != null && e.StartUtc != default)
                {
                    if (e.EndUtc == default) e.EndUtc = e.StartUtc + (duration ?? TimeSpan.FromHours(1));
                    if (e.Title.Length == 0) e.Title = L.T("(sin título)");
                    list.Add(e);
                }
                e = null;
                continue;
            }
            if (e == null || nested > 0) continue; // dentro de una alarma
            switch (name)
            {
                case "UID": e.Uid = value; break;
                case "SUMMARY": e.Title = Unescape(value); break;
                case "LOCATION": e.Location = Unescape(value); break;
                case "DESCRIPTION": e.Notes = Unescape(value); break;
                case "DTSTART": e.StartUtc = Date(head, value); break;
                case "DTEND": e.EndUtc = Date(head, value); break;
                case "DURATION": try { duration = System.Xml.XmlConvert.ToTimeSpan(value); } catch { } break;
            }
        }
        return list;
    }

    private static int Colon(string s)
    {
        bool q = false;
        for (int i = 0; i < s.Length; i++) { if (s[i] == '"') q = !q; else if (s[i] == ':' && !q) return i; }
        return -1;
    }

    private static string Unescape(string s) => s.Replace("\\n", "\n").Replace("\\N", "\n").Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\");

    private static DateTime Date(string head, string value)
    {
        bool utc = value.EndsWith('Z');
        if (!DateTime.TryParseExact(value.TrimEnd('Z'), new[] { "yyyyMMdd'T'HHmmss", "yyyyMMdd" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return default;
        if (utc) return DateTime.SpecifyKind(d, DateTimeKind.Utc);
        var zone = TimeZoneInfo.Local;
        var tz = head.Split(';').FirstOrDefault(p => p.StartsWith("TZID=", StringComparison.OrdinalIgnoreCase))?[5..].Trim('"');
        if (tz != null) try { zone = TimeZoneInfo.FindSystemTimeZoneById(tz); } catch { } // zona propia del archivo: se toma la hora local
        d = DateTime.SpecifyKind(d, DateTimeKind.Unspecified);
        return zone.IsInvalidTime(d) ? TimeZoneInfo.ConvertTimeToUtc(d.AddHours(1), zone) : TimeZoneInfo.ConvertTimeToUtc(d, zone);
    }
}

public static class CalendarStore
{
    /// <summary>Añade los eventos; una invitación actualizada (mismo UID y hora de origen) sustituye a la anterior.</summary>
    public static async Task ImportAsync(List<CalendarEvent> events)
    {
        using var db = new MailDbContext();
        var uids = events.Where(e => e.Uid.Length > 0).Select(e => e.Uid).Distinct().ToList();
        await db.Events.Where(e => uids.Contains(e.Uid)).ExecuteDeleteAsync();
        db.Events.AddRange(events);
        await db.SaveChangesAsync();
    }
}
