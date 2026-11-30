using Microsoft.EntityFrameworkCore;

namespace AutoCV.Data;

public class AppDb(DbContextOptions<AppDb> options) : DbContext(options)
{
    public DbSet<Company> Companies => Set<Company>();
    public DbSet<Application> Applications => Set<Application>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Company>(e =>
        {
            e.HasIndex(c => c.Domain);
            e.HasIndex(c => c.Cvr);
            e.HasIndex(c => c.Status);
            e.Property(c => c.Status).HasConversion<string>();
            e.HasOne(c => c.Application).WithOne(a => a.Company).HasForeignKey<Application>(a => a.CompanyId);
        });
        b.Entity<Application>(e =>
        {
            e.HasIndex(a => a.ToEmail);
            e.HasIndex(a => a.MessageId);
        });
    }

    public static AppDb Create(string dbPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        var opts = new DbContextOptionsBuilder<AppDb>().UseSqlite($"Data Source={dbPath}").Options;
        var db = new AppDb(opts);
        db.Database.EnsureCreated();
        db.AddMissingColumns();
        return db;
    }

    /// <summary>
    /// Lille "migration": tilføjer kolonner der er kommet til i modellen siden databasen blev oprettet,
    /// så eksisterende data (fundne virksomheder, sendte ansøgninger) bevares.
    /// </summary>
    private void AddMissingColumns()
    {
        var conn = Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) conn.Open();
        foreach (var entity in Model.GetEntityTypes())
        {
            var table = entity.GetTableName();
            if (table is null) continue;
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"PRAGMA table_info(\"{table}\")";
                using var r = cmd.ExecuteReader();
                while (r.Read()) existing.Add(r.GetString(1));
            }
            var store = Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table(table, null);
            foreach (var prop in entity.GetProperties())
            {
                var col = prop.GetColumnName(store);
                if (col is null || existing.Contains(col)) continue;
                var type = prop.GetColumnType();
                var clr = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
                var nullable = prop.IsNullable;
                var dflt = nullable ? "" : (clr == typeof(string) ? " NOT NULL DEFAULT ''" : " NOT NULL DEFAULT 0");
                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"{col}\" {type}{dflt}";
                alter.ExecuteNonQuery();
            }
        }
    }

    public override int SaveChanges()
    {
        Touch();
        return base.SaveChanges();
    }

    public override Task<int> SaveChangesAsync(CancellationToken ct = default)
    {
        Touch();
        return base.SaveChangesAsync(ct);
    }

    private void Touch()
    {
        foreach (var entry in ChangeTracker.Entries<Company>().Where(e => e.State == EntityState.Modified))
            entry.Entity.UpdatedAt = DateTime.UtcNow;
    }
}

/// <summary>Indsætter virksomheder uden dubletter (matcher på CVR, domæne eller navn).</summary>
public static class CompanyUpsert
{
    public static async Task<(int added, int merged)> UpsertAsync(AppDb db, IEnumerable<Company> leads, CancellationToken ct = default)
    {
        int added = 0, merged = 0;
        foreach (var lead in leads)
        {
            lead.Domain ??= Util.Domains.Normalize(lead.Website);
            var existing = await FindAsync(db, lead, ct);
            if (existing is null)
            {
                db.Companies.Add(lead);
                added++;
            }
            else
            {
                Merge(existing, lead);
                merged++;
            }
            await db.SaveChangesAsync(ct); // gem løbende, så dubletter i samme batch fanges
        }
        return (added, merged);
    }

    private static async Task<Company?> FindAsync(AppDb db, Company lead, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(lead.Cvr))
        {
            var byCvr = await db.Companies.FirstOrDefaultAsync(c => c.Cvr == lead.Cvr, ct);
            if (byCvr is not null) return byCvr;
        }
        if (!string.IsNullOrWhiteSpace(lead.Domain))
        {
            var byDomain = await db.Companies.FirstOrDefaultAsync(c => c.Domain == lead.Domain, ct);
            if (byDomain is not null) return byDomain;
        }
        var key = Util.Names.Key(lead.Name);
        if (key.Length < 3) return null;
        var candidates = await db.Companies.Where(c => c.Name.StartsWith(lead.Name.Substring(0, 2))).ToListAsync(ct);
        return candidates.FirstOrDefault(c => Util.Names.Key(c.Name) == key);
    }

    private static void Merge(Company target, Company src)
    {
        target.Cvr ??= src.Cvr;
        target.Pnr ??= src.Pnr;
        target.EmployeesInterval ??= src.EmployeesInterval;
        target.IndustryCode ??= src.IndustryCode;
        if (src.NoUnsolicited) target.NoUnsolicited = true;
        if (src.AdProtected) target.AdProtected = true;
        if (src.HiringSignal is not null && (target.HiringSignal is null || !target.HiringSignal.Contains(src.HiringSignal)))
            target.HiringSignal = target.HiringSignal is null ? src.HiringSignal : Util.Text.Truncate(target.HiringSignal + "; " + src.HiringSignal, 600);
        target.Website ??= src.Website;
        target.Domain ??= src.Domain;
        target.Address ??= src.Address;
        target.PostalCode ??= src.PostalCode;
        target.City ??= src.City;
        target.Phone ??= src.Phone;
        target.SourceContactName ??= src.SourceContactName;
        target.SourceContactEmail ??= src.SourceContactEmail;
        target.JobAdUrl ??= src.JobAdUrl;
        target.JobAdText ??= src.JobAdText;
        if (src.ApprovedTrainingPlace) target.ApprovedTrainingPlace = true;
        if (!target.Source.Split('+').Contains(src.Source)) target.Source += "+" + src.Source;
    }
}
