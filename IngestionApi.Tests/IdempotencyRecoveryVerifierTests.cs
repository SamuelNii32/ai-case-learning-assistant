using System.Runtime.CompilerServices;
using System.Text.Json;
using Api.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IngestionApi.Tests;

public sealed class IdempotencyRecoveryVerifierTests
{
    [Fact]
    public async Task CompleteDurableEvidenceCanBeSafelyRecovered()
    {
        await using var database = new RecoveryIndexJobDatabase();
        var uploadId = Guid.NewGuid();
        const string ownerId = "owner-1";
        await database.Jobs.EnqueueAsync(uploadId, ownerId);
        var verifier = new IdempotencyRecoveryVerifier(
            new RecoveryUploadRepository(new UploadListRecord(uploadId, ownerId, null, "case.pdf", DateTime.UtcNow.ToString("O"))),
            RecoveryStorage.For(uploadId),
            database.Jobs);

        var result = await verifier.VerifyAsync(Record(ownerId, uploadId));

        Assert.Equal(IdempotencyRecoveryStatus.VerifiedComplete, result.Status);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public async Task MismatchedOwnershipIsNeverRecovered()
    {
        await using var database = new RecoveryIndexJobDatabase();
        var uploadId = Guid.NewGuid();
        await database.Jobs.EnqueueAsync(uploadId, "other-owner");
        var verifier = new IdempotencyRecoveryVerifier(
            new RecoveryUploadRepository(new UploadListRecord(uploadId, "other-owner", null, "case.pdf", DateTime.UtcNow.ToString("O"))),
            RecoveryStorage.For(uploadId),
            database.Jobs);

        var result = await verifier.VerifyAsync(Record("owner-1", uploadId));

        Assert.Equal(IdempotencyRecoveryStatus.Inconsistent, result.Status);
        Assert.NotEmpty(result.Issues);
    }

    [Fact]
    public async Task MissingArtifactsAreNotTreatedAsACompletedUpload()
    {
        await using var database = new RecoveryIndexJobDatabase();
        var uploadId = Guid.NewGuid();
        await database.Jobs.EnqueueAsync(uploadId, "owner-1");
        var verifier = new IdempotencyRecoveryVerifier(
            new RecoveryUploadRepository(new UploadListRecord(uploadId, "owner-1", null, "case.pdf", DateTime.UtcNow.ToString("O"))),
            new RecoveryStorage(),
            database.Jobs);

        var result = await verifier.VerifyAsync(Record("owner-1", uploadId));

        Assert.Equal(IdempotencyRecoveryStatus.Incomplete, result.Status);
        Assert.NotEmpty(result.Issues);
    }

    private static IdempotencyRecord Record(string userId, Guid uploadId) =>
        new(userId, "key", "fingerprint", "processing", uploadId, null, null, DateTimeOffset.UtcNow.ToString("O"), DateTimeOffset.UtcNow.ToString("O"));

    private sealed class RecoveryIndexJobDatabase : IAsyncDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"casepilot-recovery-{Guid.NewGuid():N}.db");

        public RecoveryIndexJobDatabase()
        {
            var connectionString = $"Data Source={_path};Pooling=False";
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
CREATE TABLE IndexJobs (
  UploadId TEXT PRIMARY KEY,
  Status TEXT NOT NULL,
  RequestedBy TEXT NULL,
  CreatedAt TEXT NOT NULL,
  StartedAt TEXT NULL,
  CompletedAt TEXT NULL,
  Attempts INTEGER NOT NULL DEFAULT 0,
  LastError TEXT NULL,
  ResultJson TEXT NULL,
  WorkerId TEXT NULL,
  UpdatedAt TEXT NOT NULL,
  LastHeartbeatAt TEXT NULL
);";
            command.ExecuteNonQuery();
            Jobs = new IndexJobStore(new DatabaseOptions("sqlite", connectionString, LocalPath: null));
        }

        public IndexJobStore Jobs { get; }

        public ValueTask DisposeAsync()
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(_path)) File.Delete(_path);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecoveryUploadRepository(UploadListRecord? record) : IUploadRepository
    {
        public Task<UploadListRecord?> GetByIdAsync(Guid uploadId, CancellationToken cancellationToken = default) => Task.FromResult(record);
        public Task CreateAsync(UploadMetadata upload, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> CanAccessAsync(Guid uploadId, string userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> CanAccessClassAssignmentAsync(Guid uploadId, string userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> FindAccessibleClassIdAsync(Guid uploadId, string userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<HashSet<string>> GetOwnedUploadIdsAsync(string userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<List<UploadListRecord>> ListMineAsync(string userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PagedResult<UploadListRecord>> ListMinePageAsync(string userId, int page, int pageSize, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<List<UploadListRecord>> ListAllAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> GetDisplayNameAsync(Guid uploadId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<List<string>?> DeleteOwnedAsync(Guid uploadId, string userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RecoveryStorage : IDocumentStorage
    {
        private Guid? _summaryUploadId;
        private bool _pdfExists;

        public static RecoveryStorage For(Guid uploadId) => new() { _pdfExists = true, _summaryUploadId = uploadId };
        public Task<bool> PdfExistsAsync(Guid uploadId, CancellationToken cancellationToken = default) => Task.FromResult(_pdfExists);
        public Task<string?> ReadTextAsync(Guid uploadId, string suffix, CancellationToken cancellationToken = default) =>
            Task.FromResult(_summaryUploadId is Guid summaryId && suffix == DocumentArtifactSuffixes.Summary ? JsonSerializer.Serialize(new { uploadId = summaryId }) : null);
        public Task<bool> ExistsAsync(Guid uploadId, string suffix, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<string> SavePdfAsync(Guid uploadId, Stream pdfStream, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WriteJsonAsync(Guid uploadId, string suffix, object value, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WriteTextAsync(Guid uploadId, string suffix, string content, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteArtifactsAsync(Guid uploadId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> GetPdfPathAsync(Guid uploadId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async IAsyncEnumerable<StoredSummaryFile> EnumerateSummariesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
