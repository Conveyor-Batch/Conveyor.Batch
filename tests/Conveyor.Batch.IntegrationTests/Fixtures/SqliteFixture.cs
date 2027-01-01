using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Conveyor.Batch.IntegrationTests.Fixtures;

/// <summary>SQLite counterpart of the container fixtures, so provider-independent tests also run without Docker.</summary>
public sealed class SqliteFixture : ITestDatabaseFixture, IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("conveyor_batch_");

    /// <inheritdoc />
    // Before 10.0.13, Microsoft.Data.Sqlite's pool can give one connection to two threads (dotnet/efcore#39008).
    public Task<string> CreateFreshDatabaseAsync() =>
        Task.FromResult($"Data Source={Path.Combine(_directory.FullName, $"{Guid.NewGuid():N}.db")};Pooling=False");

    /// <inheritdoc />
    public void ConfigureProvider(DbContextOptionsBuilder builder, string connectionString) => builder.UseSqlite(connectionString);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _directory.Delete(recursive: true);
    }
}
