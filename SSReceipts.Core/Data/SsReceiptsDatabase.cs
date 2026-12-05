using Microsoft.EntityFrameworkCore;

namespace SSReceipts.Core.Data;

public sealed class SsReceiptsDatabase
{
    static SsReceiptsDatabase()
    {
        // Loads the bundled e_sqlite3 native library. Required before any connection,
        // including single-file publish where the library is extracted at startup.
        SQLitePCL.Batteries.Init();
    }

    public string FilePath { get; }

    public SsReceiptsDatabase(string? filePath = null)
    {
        FilePath = string.IsNullOrWhiteSpace(filePath) ? AppPaths.DatabaseFile : filePath;
    }

    public SsReceiptsDbContext CreateContext()
    {
        var directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var options = new DbContextOptionsBuilder<SsReceiptsDbContext>()
            .UseSqlite($"Data Source={FilePath}")
            .Options;
        return new SsReceiptsDbContext(options);
    }

    public async Task MigrateAndSeedAsync(CancellationToken cancellationToken = default)
    {
        await using var db = CreateContext();
        await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        await DefaultRuleSeeder.ApplyEmbeddedAsync(db, cancellationToken).ConfigureAwait(false);
    }
}
