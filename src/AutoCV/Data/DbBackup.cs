using Microsoft.Data.Sqlite;

namespace AutoCV.Data;

/// <summary>
/// Sikkerhedskopi af databasen. Den kører i WAL-tilstand, så de nyeste ændringer ligger i autocv.db-wal, indtil SQLite
/// skriver dem over i selve filen (det kan tage over et døgn, mens dashboardet kører). En almindelig filkopi af autocv.db
/// mangler dem derfor. VACUUM INTO skriver en komplet kopi, også mens dashboardet kører.
/// Gendannelse: stop dashboardet, slet autocv.db-wal og autocv.db-shm (de hører til den gamle database), og kopiér så
/// sikkerhedskopien over autocv.db.
/// </summary>
public static class DbBackup
{
    public static string BackupDir(string dbPath) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dbPath))!, "backups");

    public static string Create(string dbPath, string? destination = null)
    {
        if (destination is null)
        {
            var stem = Path.Combine(BackupDir(dbPath), $"autocv-{DateTime.Now:yyyy-MM-dd-HHmmss}");
            destination = stem + ".db";
            for (int n = 2; File.Exists(destination); n++) destination = $"{stem}-{n}.db";
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        if (File.Exists(destination)) throw new IOException($"{destination} findes allerede");
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "VACUUM INTO $dest";
            cmd.Parameters.AddWithValue("$dest", destination);
            cmd.ExecuteNonQuery();
        }
        return destination;
    }

    /// <summary>Én automatisk kopi pr. dag (ved første kørsel). Kun de nyeste <paramref name="keep"/> gemmes.</summary>
    public static string? DailyIfMissing(string dbPath, int keep = 14)
    {
        if (!File.Exists(dbPath)) return null;
        var dir = BackupDir(dbPath);
        if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, $"autocv-{DateTime.Now:yyyy-MM-dd}-*.db").Any()) return null;
        var made = Create(dbPath);
        foreach (var old in Directory.EnumerateFiles(dir, "autocv-*.db").OrderByDescending(Path.GetFileName).Skip(keep))
            File.Delete(old);
        return made;
    }
}
