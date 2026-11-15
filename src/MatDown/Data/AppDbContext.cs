using MatDown.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace MatDown.Data;

/// <summary>
/// The database (PostgreSQL). Tables are PascalCase and singular, the key is always <c>Id</c> (BIGINT), every record has CreateDate, CreateUserId, UpdateDate and UpdateUserId
/// (filled in <see cref="SaveChangesAsync(bool, CancellationToken)"/>), and a record with an <c>UpdateState</c> is deleted softly (0 = deleted, 1 = created, 2 = updated).
/// The files of the downloads are not in the database: they lie in the data volume and in the storages.
/// </summary>
public sealed class AppDbContext(DbContextOptions<AppDbContext> options, CurrentUser? current = null) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();

    public DbSet<UserSession> Sessions => Set<UserSession>();

    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();

    public DbSet<Activity> Activities => Set<Activity>();

    public DbSet<StorageLocation> StorageLocations => Set<StorageLocation>();

    public DbSet<StorageLocationAccess> StorageLocationAccess => Set<StorageLocationAccess>();

    public DbSet<Indexer> Indexers => Set<Indexer>();

    public DbSet<UsenetServer> UsenetServers => Set<UsenetServer>();

    public DbSet<Category> Categories => Set<Category>();

    public DbSet<NamingScheme> NamingSchemes => Set<NamingScheme>();

    public DbSet<QualityProfile> QualityProfiles => Set<QualityProfile>();

    public DbSet<CustomFormat> CustomFormats => Set<CustomFormat>();

    public DbSet<QualityProfileFormat> QualityProfileFormats => Set<QualityProfileFormat>();

    public DbSet<LibraryItem> LibraryItems => Set<LibraryItem>();

    public DbSet<LibraryFile> LibraryFiles => Set<LibraryFile>();

    public DbSet<DownloadJob> DownloadJobs => Set<DownloadJob>();

    public DbSet<SystemSetting> SystemSettings => Set<SystemSetting>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>(e =>
        {
            e.ToTable("User");
            e.HasIndex(x => x.Email).IsUnique();
            e.Property(x => x.Email).HasMaxLength(254);
            e.Property(x => x.DisplayName).HasMaxLength(120);
            e.Property(x => x.TimeZone).HasMaxLength(64);
            e.Property(x => x.Language).HasMaxLength(5);
            e.Property(x => x.Theme).HasMaxLength(10);
            e.Property(x => x.Scheme).HasMaxLength(10);
            e.Property(x => x.ExternalSubject).HasMaxLength(200);
            e.HasIndex(x => x.ExternalSubject).IsUnique().HasFilter("\"ExternalSubject\" IS NOT NULL");
            e.HasQueryFilter(x => x.UpdateState != SoftEntity.Deleted);
        });

        b.Entity<UserSession>(e =>
        {
            e.ToTable("UserSession");
            e.HasIndex(x => x.Token).IsUnique();
            e.HasIndex(x => x.UserId);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.UserAgent).HasMaxLength(300);
            e.Property(x => x.IpAddress).HasMaxLength(64);
            e.Property(x => x.IdentitySessionId).HasMaxLength(200);
            e.HasIndex(x => x.IdentitySessionId);
        });

        b.Entity<ApiKey>(e =>
        {
            e.ToTable("ApiKey");
            e.HasIndex(x => x.UserId);
            e.HasIndex(x => x.Hash).IsUnique();
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Name).HasMaxLength(80);
            e.Property(x => x.Hash).HasMaxLength(64);
            e.Property(x => x.Prefix).HasMaxLength(16);
        });

        b.Entity<Activity>(e =>
        {
            e.ToTable("Activity");
            e.HasIndex(x => x.OccurredDate);
            e.HasIndex(x => new { x.JobId, x.OccurredDate });
            e.Property(x => x.Action).HasMaxLength(30);
            e.Property(x => x.Target).HasMaxLength(255);
            e.Property(x => x.Detail).HasMaxLength(1000);
        });

        b.Entity<StorageLocation>(e =>
        {
            e.ToTable("StorageLocation");
            e.Property(x => x.Name).HasMaxLength(120);
            e.Property(x => x.RootPath).HasMaxLength(500);
            e.Property(x => x.Host).HasMaxLength(255);
            e.Property(x => x.Share).HasMaxLength(255);
            e.Property(x => x.Username).HasMaxLength(255);
            e.Property(x => x.SecretProtected).HasMaxLength(2000);
            e.Property(x => x.Domain).HasMaxLength(255);
            e.Property(x => x.Url).HasMaxLength(500);
            e.Property(x => x.PrivateKeyProtected).HasMaxLength(20000);
            e.Property(x => x.Note).HasMaxLength(1000);
            e.HasQueryFilter(x => x.UpdateState != SoftEntity.Deleted);
        });

        b.Entity<StorageLocationAccess>(e =>
        {
            e.ToTable("StorageLocationAccess");
            e.HasIndex(x => new { x.LocationId, x.UserId }).IsUnique();
            e.HasOne(x => x.Location).WithMany(x => x.Access).HasForeignKey(x => x.LocationId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Indexer>(e =>
        {
            e.ToTable("Indexer");
            e.Property(x => x.Name).HasMaxLength(120);
            e.Property(x => x.Url).HasMaxLength(500);
            e.Property(x => x.ApiPath).HasMaxLength(100);
            e.Property(x => x.ApiKeyProtected).HasMaxLength(2000);
            e.Property(x => x.Categories).HasMaxLength(500);
            e.Property(x => x.Capabilities).HasColumnType("jsonb");
            e.Property(x => x.LastProblem).HasMaxLength(500);
            e.Property(x => x.Note).HasMaxLength(1000);
            e.HasQueryFilter(x => x.UpdateState != SoftEntity.Deleted);
        });

        b.Entity<UsenetServer>(e =>
        {
            e.ToTable("UsenetServer");
            e.Property(x => x.Name).HasMaxLength(120);
            e.Property(x => x.Host).HasMaxLength(255);
            e.Property(x => x.Username).HasMaxLength(255);
            e.Property(x => x.PasswordProtected).HasMaxLength(2000);
            e.Property(x => x.LastProblem).HasMaxLength(500);
            e.Property(x => x.Note).HasMaxLength(1000);
            e.HasQueryFilter(x => x.UpdateState != SoftEntity.Deleted);
        });

        b.Entity<Category>(e =>
        {
            e.ToTable("Category");
            e.HasIndex(x => x.Name).IsUnique().HasFilter("\"UpdateState\" <> 0");
            e.HasOne(x => x.StorageLocation).WithMany().HasForeignKey(x => x.StorageLocationId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.NamingScheme).WithMany().HasForeignKey(x => x.NamingSchemeId).OnDelete(DeleteBehavior.SetNull);
            e.Property(x => x.Name).HasMaxLength(60);
            e.Property(x => x.Folder).HasMaxLength(500);
            e.Property(x => x.IndexerCategories).HasMaxLength(500);
            e.Property(x => x.Note).HasMaxLength(1000);
            e.HasQueryFilter(x => x.UpdateState != SoftEntity.Deleted);
        });

        b.Entity<NamingScheme>(e =>
        {
            e.ToTable("NamingScheme");
            e.Property(x => x.Name).HasMaxLength(120);
            e.Property(x => x.FolderTemplate).HasMaxLength(500);
            e.Property(x => x.FileTemplate).HasMaxLength(500);
            e.Property(x => x.SpaceReplacement).HasMaxLength(5);
            e.Property(x => x.InvalidReplacement).HasMaxLength(5);
            e.Property(x => x.Note).HasMaxLength(1000);
            e.HasQueryFilter(x => x.UpdateState != SoftEntity.Deleted);
        });

        b.Entity<QualityProfile>(e =>
        {
            e.ToTable("QualityProfile");
            e.Property(x => x.Name).HasMaxLength(120);
            e.Property(x => x.Qualities).HasMaxLength(500);
            e.Property(x => x.Languages).HasMaxLength(100);
            e.Property(x => x.Note).HasMaxLength(1000);
            e.HasQueryFilter(x => x.UpdateState != SoftEntity.Deleted);
        });

        b.Entity<CustomFormat>(e =>
        {
            e.ToTable("CustomFormat");
            e.Property(x => x.Name).HasMaxLength(120);
            e.Property(x => x.Pattern).HasMaxLength(1000);
            e.Property(x => x.Note).HasMaxLength(1000);
            e.HasQueryFilter(x => x.UpdateState != SoftEntity.Deleted);
        });

        b.Entity<QualityProfileFormat>(e =>
        {
            e.ToTable("QualityProfileFormat");
            e.HasIndex(x => new { x.QualityProfileId, x.CustomFormatId }).IsUnique();
            e.HasOne(x => x.QualityProfile).WithMany(x => x.Formats).HasForeignKey(x => x.QualityProfileId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.CustomFormat).WithMany().HasForeignKey(x => x.CustomFormatId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<LibraryItem>(e =>
        {
            e.ToTable("LibraryItem");
            e.HasIndex(x => new { x.MediaType, x.Title });
            e.HasIndex(x => x.Status);
            e.HasOne(x => x.QualityProfile).WithMany().HasForeignKey(x => x.QualityProfileId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Category).WithMany().HasForeignKey(x => x.CategoryId).OnDelete(DeleteBehavior.SetNull);
            e.Property(x => x.Title).HasMaxLength(500);
            e.Property(x => x.Creator).HasMaxLength(300);
            e.Property(x => x.Series).HasMaxLength(300);
            e.Property(x => x.SeriesIndex).HasMaxLength(20);
            e.Property(x => x.Isbn).HasMaxLength(20);
            e.Property(x => x.Language).HasMaxLength(10);
            e.Property(x => x.Description).HasMaxLength(10000);
            e.Property(x => x.CoverUrl).HasMaxLength(1000);
            e.Property(x => x.ExternalIds).HasMaxLength(2000);
            e.Property(x => x.SearchTerm).HasMaxLength(500);
            e.Property(x => x.SubscriptionUrl).HasMaxLength(1000);
            e.Property(x => x.Note).HasMaxLength(2000);
            e.HasQueryFilter(x => x.UpdateState != SoftEntity.Deleted);
        });

        b.Entity<LibraryFile>(e =>
        {
            e.ToTable("LibraryFile");
            e.HasIndex(x => x.LibraryItemId);
            e.HasIndex(x => new { x.LibraryItemId, x.SourceId });
            e.HasOne(x => x.LibraryItem).WithMany(x => x.Files).HasForeignKey(x => x.LibraryItemId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Path).HasMaxLength(2000);
            e.Property(x => x.Quality).HasMaxLength(40);
            e.Property(x => x.ReleaseTitle).HasMaxLength(500);
            e.Property(x => x.SourceId).HasMaxLength(200);
        });

        b.Entity<DownloadJob>(e =>
        {
            e.ToTable("DownloadJob");
            e.HasIndex(x => x.Token).IsUnique();
            e.HasIndex(x => new { x.Status, x.Priority, x.QueuePosition });
            e.HasIndex(x => x.CompletedDate);
            e.HasIndex(x => x.LibraryItemId);
            e.HasOne(x => x.Category).WithMany().HasForeignKey(x => x.CategoryId).OnDelete(DeleteBehavior.SetNull);
            e.Property(x => x.Name).HasMaxLength(500);
            e.Property(x => x.Source).HasMaxLength(4000);
            e.Property(x => x.SourceDetail).HasColumnType("jsonb");
            e.Property(x => x.PasswordProtected).HasMaxLength(2000);
            e.Property(x => x.Error).HasMaxLength(2000);
            e.Property(x => x.StageLog).HasMaxLength(20000);
            e.Property(x => x.StoragePath).HasMaxLength(2000);
            e.Property(x => x.ReleaseTitle).HasMaxLength(500);
            e.Property(x => x.Quality).HasMaxLength(40);
            e.Property(x => x.AddedBy).HasMaxLength(20);
        });

        b.Entity<SystemSetting>(e =>
        {
            e.ToTable("SystemSetting");
            e.Property(x => x.PublicUrl).HasMaxLength(300);
            e.Property(x => x.ScheduledFrom).HasMaxLength(5);
            e.Property(x => x.ScheduledTo).HasMaxLength(5);
            e.Property(x => x.TimeZone).HasMaxLength(64);
            e.Property(x => x.AnnasArchiveDomain).HasMaxLength(200);
            e.Property(x => x.YtDlpFormat).HasMaxLength(300);
            e.Property(x => x.YtDlpMergeFormat).HasMaxLength(10);
            e.Property(x => x.YtDlpSubtitles).HasMaxLength(100);
            e.Property(x => x.YtDlpCookiesProtected).HasMaxLength(200000);
        });
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        Stamp();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        Stamp();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>Fills the audit columns, and turns the delete of a soft record into UpdateState 0.</summary>
    private void Stamp()
    {
        var now = DateTime.UtcNow;
        var user = current?.Id;
        foreach (var entry in ChangeTracker.Entries<Entity>().ToList())
        {
            var entity = entry.Entity;
            if (entry.State == EntityState.Deleted && entity is SoftEntity soft)
            {
                entry.State = EntityState.Modified;
                soft.UpdateState = SoftEntity.Deleted;
            }

            switch (entry.State)
            {
                case EntityState.Added:
                    if (entity.CreateDate == default)
                    {
                        entity.CreateDate = now;
                    }

                    entity.CreateUserId ??= user;
                    entity.UpdateDate = now;
                    entity.UpdateUserId = user ?? entity.CreateUserId;
                    break;
                case EntityState.Modified:
                    entity.UpdateDate = now;
                    entity.UpdateUserId = user ?? entity.UpdateUserId;
                    if (entity is SoftEntity { UpdateState: not SoftEntity.Deleted } updated)
                    {
                        updated.UpdateState = SoftEntity.Updated;
                    }

                    break;
            }
        }
    }
}

/// <summary>For <c>dotnet ef migrations add</c>: no database is needed to create a migration.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
        => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=matdown;Username=matdown;Password=matdown").Options);
}
