using Api.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IngestionApi.Tests;

public sealed class UploadRepositoryTests
{
    [Fact]
    public async Task ListMinePageAsyncPaginatesCountsOrdersTiesAndIsolatesUsers()
    {
        await using var database = new UploadRepositoryDatabase();
        var oldest = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var tiedLower = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var tiedHigher = Guid.Parse("00000000-0000-0000-0000-000000000003");
        var middle = Guid.Parse("00000000-0000-0000-0000-000000000004");

        await database.InsertAsync(oldest, "owner-1", "2026-01-01T00:00:00.0000000Z");
        await database.InsertAsync(middle, "owner-1", "2026-01-02T00:00:00.0000000Z");
        await database.InsertAsync(tiedLower, "owner-1", "2026-01-03T00:00:00.0000000Z");
        await database.InsertAsync(tiedHigher, "owner-1", "2026-01-03T00:00:00.0000000Z");
        await database.InsertAsync(
            Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"),
            "owner-2",
            "2026-01-04T00:00:00.0000000Z");

        var firstPage = await database.Repository.ListMinePageAsync("owner-1", 1, 2);
        var secondPage = await database.Repository.ListMinePageAsync("owner-1", 2, 2);

        Assert.Equal(4, firstPage.TotalCount);
        Assert.Equal(4, secondPage.TotalCount);
        Assert.Equal([tiedHigher, tiedLower], firstPage.Items.Select(item => item.UploadId));
        Assert.Equal([middle, oldest], secondPage.Items.Select(item => item.UploadId));
        Assert.All(firstPage.Items.Concat(secondPage.Items), item => Assert.Equal("owner-1", item.UserId));
    }

    [Fact]
    public async Task ListMinePageAsyncReturnsAnEmptyPageWithZeroTotal()
    {
        await using var database = new UploadRepositoryDatabase();
        await database.InsertAsync(Guid.NewGuid(), "another-owner", "2026-01-01T00:00:00.0000000Z");

        var result = await database.Repository.ListMinePageAsync("owner-with-no-uploads", 1, 10);

        Assert.Empty(result.Items);
        Assert.Equal(0, result.TotalCount);
        Assert.Equal(1, result.Page);
        Assert.Equal(10, result.PageSize);
    }

    [Fact]
    public async Task ListMinePageAsyncNormalizesInvalidValuesCapsPageSizeAndAvoidsOffsetOverflow()
    {
        await using var database = new UploadRepositoryDatabase();
        await database.InsertAsync(Guid.NewGuid(), "owner-1", "2026-01-01T00:00:00.0000000Z");

        var defaults = await database.Repository.ListMinePageAsync("owner-1", 0, 0);
        var capped = await database.Repository.ListMinePageAsync("owner-1", 1, int.MaxValue);
        var distantPage = await database.Repository.ListMinePageAsync(
            "owner-1",
            int.MaxValue,
            Pagination.MaxPageSize);

        Assert.Equal(1, defaults.Page);
        Assert.Equal(Pagination.DefaultPageSize, defaults.PageSize);
        Assert.Single(defaults.Items);
        Assert.Equal(Pagination.MaxPageSize, capped.PageSize);
        Assert.Single(capped.Items);
        Assert.Equal(int.MaxValue, distantPage.Page);
        Assert.Empty(distantPage.Items);
        Assert.Equal(1, distantPage.TotalCount);
    }

    [Fact]
    public async Task ListMinePageAsyncHonorsCancellation()
    {
        await using var database = new UploadRepositoryDatabase();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            database.Repository.ListMinePageAsync("owner-1", 1, 10, cancellation.Token));
    }

    private sealed class UploadRepositoryDatabase : IAsyncDisposable
    {
        private readonly string _path = Path.Combine(
            Path.GetTempPath(),
            $"casepilot-upload-repository-{Guid.NewGuid():N}.db");

        public UploadRepositoryDatabase()
        {
            var connectionString = $"Data Source={_path};Pooling=False";
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
CREATE TABLE Uploads (
  UploadId TEXT PRIMARY KEY,
  UserId TEXT NOT NULL,
  FilePath TEXT NOT NULL,
  Name TEXT NULL,
  OriginalFileName TEXT NULL,
  CreatedAt TEXT NOT NULL
);";
            command.ExecuteNonQuery();

            Repository = new SqliteUploadRepository(
                new DatabaseOptions("sqlite", connectionString, LocalPath: null));
        }

        public SqliteUploadRepository Repository { get; }

        public async Task InsertAsync(Guid uploadId, string userId, string createdAt)
        {
            await using var connection = new SqliteConnection($"Data Source={_path};Pooling=False");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = @"
INSERT INTO Uploads (UploadId, UserId, FilePath, Name, OriginalFileName, CreatedAt)
VALUES (@uploadId, @userId, @filePath, NULL, @fileName, @createdAt);";
            command.Parameters.AddWithValue("@uploadId", uploadId.ToString());
            command.Parameters.AddWithValue("@userId", userId);
            command.Parameters.AddWithValue("@filePath", $"/cache/{uploadId}.pdf");
            command.Parameters.AddWithValue("@fileName", $"{uploadId}.pdf");
            command.Parameters.AddWithValue("@createdAt", createdAt);
            await command.ExecuteNonQueryAsync();
        }

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();

            if (File.Exists(_path))
                File.Delete(_path);

            return ValueTask.CompletedTask;
        }
    }
}
