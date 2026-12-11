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
    /// <param name="log">Får besked, når en virksomhed, der allerede er søgt, har et nyt opslag (én ansøgning pr. virksomhed).</param>
    public static async Task<(int added, int merged)> UpsertAsync(AppDb db, IEnumerable<Company> leads, CancellationToken ct = default, Action<string>? log = null)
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
                if (NewPostingAtContacted(existing, lead) is { } note) log?.Invoke(note);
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

    /// <summary>
    /// En besked, hvis en virksomhed, der allerede er søgt (eller har et udkast), har et opslag, vi ikke kendte.
    /// Der er kun én ansøgning pr. virksomhed, så det må du selv tage stilling til. "Kontakt aldrig" nævnes ikke.
    /// </summary>
    public static string? NewPostingAtContacted(Company existing, Company lead)
    {
        if (lead.JobAdUrl is null || lead.JobAdUrl == existing.JobAdUrl) return null;
        if (existing.Status is not (CompanyStatus.Drafted or CompanyStatus.Approved or CompanyStatus.Sent or CompanyStatus.Replied or CompanyStatus.Bounced))
            return null;
        var title = lead.JobAdText?.Split('\n')[0].Replace("Titel: ", "") ?? "opslag";
        return $"  ★ {existing.Name} (står som {existing.Status}) har et nyt opslag: \"{title}\" {lead.JobAdUrl}";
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
        bool newPosting = target.JobAdUrl is null && src.JobAdUrl is not null;
        target.JobAdUrl ??= src.JobAdUrl;
        target.JobAdText ??= src.JobAdText;
        // Et opslags egen kontakt-e-mail hører til opslaget; ellers kun hvis vi ikke har en i forvejen
        target.SourceContactEmail = newPosting && src.SourceContactEmail is not null ? src.SourceContactEmail : target.SourceContactEmail ?? src.SourceContactEmail;
        // Et nyt opslag giver en virksomhed uden e-mail (eller en styrelse/kommune, der kun ansætter via opslag) en ny chance
        if (newPosting && (target.Status == CompanyStatus.NoEmail
            || (target.Status == CompanyStatus.Skipped && Enrichment.StateEmployer.IsSkipNote(target.StatusNote))))
        {
            target.Status = CompanyStatus.New;
            target.StatusNote = "Nyt opslag: søges via opslaget";
        }
        else if (newPosting && target.Status == CompanyStatus.Enriched && Discovery.ItJobs.ApplyViaPosting(target))
        {
            // Allerede beriget, men endnu ikke skrevet: søg opslaget via dets side frem for at skrive til info@
            target.ApplyUrl = target.JobAdUrl;
            target.StatusNote = "Søges via opslaget (ingen e-mail i opslaget): du uploader selv";
        }
        if (src.ApprovedTrainingPlace) target.ApprovedTrainingPlace = true;
        if (!target.Source.Split('+').Contains(src.Source)) target.Source += "+" + src.Source;
    }
}
