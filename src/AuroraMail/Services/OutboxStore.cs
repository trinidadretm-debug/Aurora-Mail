using System.Text.Json;
using AuroraMail.Data;

namespace AuroraMail.Services;

public enum OutboxState
{
    /// <summary>Esperando: deshacer envío, hora programada o próximo reintento.</summary>
    Waiting,
    Sending,
    /// <summary>El servidor lo rechazó o faltan datos: necesita al usuario.</summary>
    Failed,
    /// <summary>Se cortó mientras se entregaba: puede que ya se enviara. No se reenvía solo.</summary>
    Uncertain
}

public class OutboxItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public Draft Draft { get; set; } = new();
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime DueUtc { get; set; } = DateTime.UtcNow;
    public bool Scheduled { get; set; }
    public OutboxState State { get; set; }
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    /// <summary>Message-ID fijo: si se reintenta, el servidor puede reconocer que es el mismo correo.</summary>
    public string MessageId { get; set; } = "";
}

/// <summary>Correos pendientes de salir, guardados en disco (un JSON y una carpeta de adjuntos por correo).</summary>
internal static class OutboxStore
{
    private static string Dir => Path.Combine(AppPaths.DataDir, "outbox");
    private static string FileOf(string id) => Path.Combine(Dir, id + ".json");
    public static string FilesDir(string id) => Path.Combine(Dir, id);

    public static List<OutboxItem> Load()
    {
        var list = new List<OutboxItem>();
        if (!Directory.Exists(Dir)) return list;
        foreach (var f in Directory.GetFiles(Dir, "*.json"))
            try { if (JsonSerializer.Deserialize<OutboxItem>(File.ReadAllText(f)) is { } i) list.Add(i); }
            catch (Exception ex) { App.Log(ex); }
        return list;
    }

    /// <summary>Copia los adjuntos junto al correo: si el original se mueve o se borra, el envío no se rompe.</summary>
    public static void CopyAttachments(OutboxItem item)
    {
        var copies = new List<string>();
        foreach (var path in item.Draft.Attachments)
        {
            var folder = Path.Combine(FilesDir(item.Id), copies.Count.ToString());
            Directory.CreateDirectory(folder);
            var copy = Path.Combine(folder, Path.GetFileName(path));
            File.Copy(path, copy);
            copies.Add(copy);
        }
        item.Draft.Attachments = copies;
    }

    public static void Save(OutboxItem item)
    {
        Directory.CreateDirectory(Dir);
        var tmp = FileOf(item.Id) + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create))
        {
            JsonSerializer.Serialize(fs, item);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, FileOf(item.Id), overwrite: true);
    }

    public static void Delete(string id)
    {
        try { File.Delete(FileOf(id)); } catch (Exception ex) { App.Log(ex); }
        try { if (Directory.Exists(FilesDir(id))) Directory.Delete(FilesDir(id), true); } catch { }
    }
}
