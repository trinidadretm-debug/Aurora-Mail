using AuroraMail.Models;
using Microsoft.EntityFrameworkCore;

namespace AuroraMail.Data;

/// <summary>Caché local SQLite (%LocalAppData%\AuroraMail\aurora.db). Un contexto por operación.</summary>
public class MailDbContext : DbContext
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<MailFolder> Folders => Set<MailFolder>();
    public DbSet<MailMessage> Messages => Set<MailMessage>();
    public DbSet<PendingAction> PendingActions => Set<PendingAction>();

    public DbSet<MessageMeta> Metas => Set<MessageMeta>();
    public DbSet<MailRule> Rules => Set<MailRule>();
    public DbSet<MailTemplate> Templates => Set<MailTemplate>();
    public DbSet<FollowUp> FollowUps => Set<FollowUp>();
    public DbSet<Contact> Contacts => Set<Contact>();
    public DbSet<CalendarEvent> Events => Set<CalendarEvent>();

    public static string DbPath => Path.Combine(AppPaths.DataDir, "aurora.db");

    protected override void OnConfiguring(DbContextOptionsBuilder options)
        => options.UseSqlite($"Data Source={DbPath}");

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<MailFolder>().HasIndex(f => new { f.AccountId, f.FullName }).IsUnique();
        b.Entity<MailMessage>().HasIndex(m => new { m.FolderId, m.Uid }).IsUnique();
        b.Entity<MailMessage>().HasIndex(m => m.Date);
        b.Entity<MailMessage>().HasIndex(m => m.AccountId);
        b.Entity<MailMessage>().HasIndex(m => m.ThreadKey);
        b.Entity<MailMessage>().HasIndex(m => new { m.FolderId, m.DateTicks });
        b.Entity<MessageMeta>().HasIndex(m => new { m.AccountId, m.MessageId }).IsUnique();
    }

    public static void Initialize()
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        using var db = new MailDbContext();
        db.Database.EnsureCreated();
        // Reparación: si el archivo existe pero quedó sin tablas (escritura interrumpida o perdida),
        // EnsureCreated no hace nada; se crean aquí. No hay datos que perder: el archivo está vacío.
        var conn0 = db.Database.GetDbConnection();
        conn0.Open();
        using (var cmd = conn0.CreateCommand())
        {
            cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='Accounts';";
            if (Convert.ToInt64(cmd.ExecuteScalar()) == 0)
            {
                App.Trace("Base de datos sin tablas: se crean de nuevo.");
                Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions
                    .GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>(db.Database).CreateTables();
            }
        }
        // WAL: lecturas de la UI concurrentes con las escrituras de sincronización.
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        Migrate(db);
    }

    /// <summary>
    /// Migraciones ligeras: EnsureCreated no añade columnas a una BD existente,
    /// así que las columnas nuevas se agregan aquí sin perder datos.
    /// </summary>
    private static void Migrate(MailDbContext db)
    {
        var conn = db.Database.GetDbConnection();
        conn.Open();
        AddColumns(conn, "Accounts",
            ("SignatureLogoPath", "TEXT NULL"), ("SignatureLogoWidth", "INTEGER NOT NULL DEFAULT 160"),
            ("SignatureStyle", "TEXT NOT NULL DEFAULT 'simple'"), ("SignatureTemplateJson", "TEXT NULL"));
        AddColumns(conn, "Messages",
            ("DateTicks", "INTEGER NOT NULL DEFAULT 0"), ("Category", "INTEGER NOT NULL DEFAULT -1"), ("Sparse", "INTEGER NOT NULL DEFAULT 0"));
        CreateMissingTables(db, conn);
        FillDateTicks(conn);
    }

    private static void AddColumns(System.Data.Common.DbConnection conn, string table, params (string Name, string Type)[] columns)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"PRAGMA table_info({table});";
            using var r = cmd.ExecuteReader();
            while (r.Read()) existing.Add(r.GetString(1));
        }
        foreach (var (name, type) in columns.Where(c => !existing.Contains(c.Name)))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {name} {type};";
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Crea las tablas e índices del modelo que aún no existan (BD de una versión anterior).</summary>
    private static void CreateMissingTables(MailDbContext db, System.Data.Common.DbConnection conn)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master;";
            using var r = cmd.ExecuteReader();
            while (r.Read()) existing.Add(r.GetString(0));
        }
        foreach (var raw in db.Database.GenerateCreateScript().Split(';'))
        {
            var sql = raw.Trim();
            var m = System.Text.RegularExpressions.Regex.Match(sql, "^CREATE (?:UNIQUE )?(?:TABLE|INDEX) \"([^\"]+)\"");
            if (!m.Success || existing.Contains(m.Groups[1].Value)) continue;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
    }

    private static void FillDateTicks(System.Data.Common.DbConnection conn)
    {
        var rows = new List<(long Id, long Ticks)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Id, Date FROM Messages WHERE DateTicks = 0;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (DateTimeOffset.TryParse(r.GetString(1), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d))
                    rows.Add((r.GetInt64(0), d.UtcTicks));
        }
        if (rows.Count == 0) return;
        using var tx = conn.BeginTransaction();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE Messages SET DateTicks = $t WHERE Id = $i;";
            var t = cmd.CreateParameter(); t.ParameterName = "$t"; cmd.Parameters.Add(t);
            var i = cmd.CreateParameter(); i.ParameterName = "$i"; cmd.Parameters.Add(i);
            foreach (var row in rows) { t.Value = row.Ticks; i.Value = row.Id; cmd.ExecuteNonQuery(); }
        }
        tx.Commit();
    }
}

public static class AppPaths
{
    /// <summary>
    /// Perfil aislado (variable AURORA_PROFILE) para pruebas: carpeta de datos, credenciales e instancia propias,
    /// sin tocar los datos del usuario ni la integración con Windows.
    /// </summary>
    public static string? Profile { get; } = Environment.GetEnvironmentVariable("AURORA_PROFILE") is { Length: > 0 } p
        ? new string(p.Where(char.IsLetterOrDigit).ToArray()) : null;
    public static string Suffix => Profile == null ? "" : "-" + Profile;
    public static string DataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuroraMail" + (Profile == null ? "" : "-" + Profile));
    public static string TempDir => Path.Combine(DataDir, "temp");
    public static string AvatarDir => Path.Combine(DataDir, "avatars");

    /// <summary>Borra los adjuntos abiertos o preparados en sesiones anteriores (más de un día).</summary>
    public static void CleanTemp()
    {
        try
        {
            if (!Directory.Exists(TempDir)) return;
            foreach (var f in Directory.EnumerateFiles(TempDir)) TryDelete(() => File.Delete(f), File.GetLastWriteTime(f));
            foreach (var sub in new[] { "abiertos", "vista" })
            {
                var dir = Path.Combine(TempDir, sub);
                if (Directory.Exists(dir))
                    foreach (var d in Directory.EnumerateDirectories(dir)) TryDelete(() => Directory.Delete(d, true), Directory.GetLastWriteTime(d));
            }
        }
        catch { }
        static void TryDelete(Action delete, DateTime when) { if (when < DateTime.Now.AddDays(-1)) try { delete(); } catch { } }
    }
}
