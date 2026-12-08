using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OrderMonitor.Core;

namespace OrderMonitor.Infrastructure;

public class MonitorDbContext(DbContextOptions<MonitorDbContext> options) : DbContext(options)
{
    public DbSet<ExecutionRecord> Executions => Set<ExecutionRecord>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        var e = model.Entity<ExecutionRecord>();
        e.HasIndex(x => new { x.ProviderId, x.StoreHost, x.FinishedAt });
        e.Property(x => x.Status).HasConversion<string>();
        e.Property(x => x.PaymentMethod).HasConversion<string>();
    }
}

public class SqliteExecutionRepository : IExecutionRepository
{
    private readonly DbContextOptions<MonitorDbContext> _options;

    public SqliteExecutionRepository(string databasePath)
    {
        _options = new DbContextOptionsBuilder<MonitorDbContext>()
            .UseSqlite($"Data Source={databasePath};Pooling=False").Options;
        using var db = new MonitorDbContext(_options);
        db.Database.EnsureCreated();
    }

    public async Task AddAsync(ExecutionRecord record, CancellationToken ct = default)
    {
        await using var db = new MonitorDbContext(_options);
        db.Executions.Add(record);
        await db.SaveChangesAsync(ct);
    }

    public async Task<List<ExecutionRecord>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = new MonitorDbContext(_options);
        return await db.Executions.AsNoTracking().OrderByDescending(x => x.StartedAt).ToListAsync(ct);
    }
}

public class AppSettings
{
    public StoreSettings Store { get; set; } = new();
}

public class SettingsStore(string path)
{
    public AppSettings Load()
    {
        if (!File.Exists(path)) return new AppSettings();
        return JsonSerializer.Deserialize<SettingsFile>(File.ReadAllText(path))?.Settings ?? new AppSettings();
    }

    private class SettingsFile
    {
        public AppSettings Settings { get; set; } = new();
    }
}
