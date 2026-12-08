using Api.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IngestionApi.Tests;

public sealed class IdempotencyRepositoryTests
{
    [Fact]
    public async Task FirstClaimWinsAndDuplicateClaimDoesNotReplaceIt()
    {
        await using var database = new IdempotencyDatabase();
        var firstUpload = Guid.NewGuid();

        Assert.True(await database.Repository.TryClaimAsync("user-1", "key-1", "fingerprint-a", firstUpload));
        Assert.False(await database.Repository.TryClaimAsync("user-1", "key-1", "fingerprint-b", Guid.NewGuid()));

        var record = await database.Repository.GetAsync("user-1", "key-1");
        Assert.NotNull(record);
        Assert.Equal("fingerprint-a", record.RequestFingerprint);
        Assert.Equal(firstUpload, record.UploadId);
        Assert.Equal("processing", record.Status);
    }

    [Fact]
    public async Task SameKeyIsScopedToTheAuthenticatedUser()
    {
        await using var database = new IdempotencyDatabase();

        Assert.True(await database.Repository.TryClaimAsync("user-1", "shared", "fingerprint-a", Guid.NewGuid()));
        Assert.True(await database.Repository.TryClaimAsync("user-2", "shared", "fingerprint-b", Guid.NewGuid()));
        Assert.Null(await database.Repository.GetAsync("user-3", "shared"));
    }

    [Fact]
    public async Task CompletionStoresReplayableResponseAndIsTerminal()
    {
        await using var database = new IdempotencyDatabase();
        var uploadId = Guid.NewGuid();
        const string response = "{\"uploadId\":\"example\"}";
        Assert.True(await database.Repository.TryClaimAsync("user-1", "key-1", "fingerprint", uploadId));

        Assert.True(await database.Repository.MarkCompletedAsync("user-1", "key-1", uploadId, 201, response));
        Assert.False(await database.Repository.MarkFailedAsync("user-1", "key-1", uploadId, 500, "{}"));

        var record = await database.Repository.GetAsync("user-1", "key-1");
        Assert.NotNull(record);
        Assert.Equal("completed", record.Status);
        Assert.Equal(201, record.StatusCode);
        Assert.Equal(response, record.ResponseBody);
    }

    [Fact]
    public async Task TerminalUpdateRequiresTheOriginalUserKeyAndReservedUpload()
    {
        await using var database = new IdempotencyDatabase();
        var uploadId = Guid.NewGuid();
        Assert.True(await database.Repository.TryClaimAsync("user-1", "key-1", "fingerprint", uploadId));

        Assert.False(await database.Repository.MarkFailedAsync("user-2", "key-1", uploadId, 500, "{}"));
        Assert.False(await database.Repository.MarkFailedAsync("user-1", "other-key", uploadId, 500, "{}"));
        Assert.False(await database.Repository.MarkFailedAsync("user-1", "key-1", Guid.NewGuid(), 500, "{}"));
        Assert.True(await database.Repository.MarkFailedAsync("user-1", "key-1", uploadId, 500, "{}"));
    }

    private sealed class IdempotencyDatabase : IAsyncDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"casepilot-idempotency-{Guid.NewGuid():N}.db");

        public IdempotencyDatabase()
        {
            var connectionString = $"Data Source={_path};Pooling=False";
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
CREATE TABLE IdempotencyRecords (
  UserId TEXT NOT NULL,
  IdempotencyKey TEXT NOT NULL,
  RequestFingerprint TEXT NOT NULL,
  Status TEXT NOT NULL,
  UploadId TEXT NULL,
  StatusCode INTEGER NULL,
  ResponseBody TEXT NULL,
  CreatedAt TEXT NOT NULL,
  UpdatedAt TEXT NOT NULL,
  PRIMARY KEY (UserId, IdempotencyKey)
);";
            command.ExecuteNonQuery();
            Repository = new SqliteIdempotencyRepository(
                new DatabaseOptions("sqlite", connectionString, LocalPath: null));
        }

        public SqliteIdempotencyRepository Repository { get; }

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(_path))
                File.Delete(_path);
            return ValueTask.CompletedTask;
        }
    }
}
