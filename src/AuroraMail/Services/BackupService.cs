using AuroraMail.Helpers;
using System.IO.Compression;
using AuroraMail.Data;
using AuroraMail.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AuroraMail.Services;

/// <summary>Copia de seguridad en un .zip (cuentas, ajustes, correos guardados, firmas…). Nunca incluye contraseñas ni claves.</summary>
public static class BackupService
{
    private static readonly string[] Folders = { "logos", "drafts", "outbox" };
    private static string Pending => Path.Combine(AppPaths.DataDir, "restaurar.zip");

    public static async Task CreateAsync(string zipPath) => await Task.Run(() =>
    {
        SettingsService.Save();
        Directory.CreateDirectory(AppPaths.TempDir);
        var db = Path.Combine(AppPaths.TempDir, "copia-" + Guid.NewGuid().ToString("N") + ".db");
        var tmp = zipPath + ".tmp";
        try
        {
            using (var ctx = new MailDbContext()) ctx.Database.ExecuteSql($"VACUUM INTO {db}"); // copia coherente con la app en marcha
            File.Delete(tmp);
            using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(db, "aurora.db");
                zip.CreateEntryFromFile(Path.Combine(AppPaths.DataDir, "settings.json"), "settings.json");
                foreach (var f in Folders)
                {
                    var dir = Path.Combine(AppPaths.DataDir, f);
                    if (!Directory.Exists(dir)) continue;
                    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                        zip.CreateEntryFromFile(file, Path.GetRelativePath(AppPaths.DataDir, file).Replace('\\', '/'));
                }
            }
            File.Move(tmp, zipPath, overwrite: true);
        }
        finally { try { SqliteConnection.ClearAllPools(); File.Delete(db); File.Delete(tmp); } catch { } }
    });

    /// <summary>Comprueba la copia y la deja preparada; se aplica al arrancar, con la base de datos cerrada.</summary>
    public static async Task PrepareRestoreAsync(string zipPath) => await Task.Run(() =>
    {
        using (var zip = ZipFile.OpenRead(zipPath))
            if (zip.GetEntry("aurora.db") == null || zip.GetEntry("settings.json") == null)
                throw new InvalidDataException(L.T("El archivo no es una copia de seguridad de Aurora Mail."));
        File.Copy(zipPath, Pending, overwrite: true);
    });

    public static void ApplyPendingRestore()
    {
        if (!File.Exists(Pending)) return;
        var stage = Path.Combine(AppPaths.DataDir, "restaurando");
        try
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
            Directory.CreateDirectory(stage);
            var root = Path.GetFullPath(stage) + Path.DirectorySeparatorChar;
            using (var zip = ZipFile.OpenRead(Pending))
                foreach (var e in zip.Entries.Where(e => e.Name.Length > 0))
                {
                    bool known = e.FullName is "aurora.db" or "settings.json" || Folders.Any(f => e.FullName.StartsWith(f + "/", StringComparison.Ordinal));
                    var to = Path.GetFullPath(Path.Combine(stage, e.FullName));
                    if (!known || !to.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // nada fuera de la carpeta de datos
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    e.ExtractToFile(to);
                }
            var before = Accounts(MailDbContext.DbPath);
            var after = Accounts(Path.Combine(stage, "aurora.db"));
            SqliteConnection.ClearAllPools();

            // Lo actual se aparta, no se borra.
            var keep = Path.Combine(AppPaths.DataDir, "antes-de-restaurar-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(keep);
            foreach (var f in new[] { "aurora.db", "aurora.db-wal", "aurora.db-shm", "settings.json" })
                if (File.Exists(Path.Combine(AppPaths.DataDir, f))) File.Move(Path.Combine(AppPaths.DataDir, f), Path.Combine(keep, f));
            foreach (var f in Folders)
                if (Directory.Exists(Path.Combine(AppPaths.DataDir, f))) Directory.Move(Path.Combine(AppPaths.DataDir, f), Path.Combine(keep, f));
            foreach (var f in Directory.GetFiles(stage)) File.Move(f, Path.Combine(AppPaths.DataDir, Path.GetFileName(f)));
            foreach (var d in Directory.GetDirectories(stage)) Directory.Move(d, Path.Combine(AppPaths.DataDir, Path.GetFileName(d)));
            Directory.Delete(stage, true);

            // El número de cuenta puede corresponder ahora a otro correo: su contraseña guardada no debe usarse con él.
            foreach (var (id, email) in after)
                if (!before.TryGetValue(id, out var old) || !old.Equals(email, StringComparison.OrdinalIgnoreCase)) CredentialService.RemoveAll(id);
        }
        catch (Exception ex) { App.Log(ex); }
        finally { try { File.Delete(Pending); } catch { } }
    }

    private static Dictionary<int, string> Accounts(string db)
    {
        var d = new Dictionary<int, string>();
        if (!File.Exists(db)) return d;
        try
        {
            using var c = new SqliteConnection($"Data Source={db};Pooling=False");
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT Id, Email FROM Accounts";
            using var r = cmd.ExecuteReader();
            while (r.Read()) d[r.GetInt32(0)] = r.GetString(1);
        }
        catch (Exception ex) { App.Log(ex); }
        return d;
    }
}
