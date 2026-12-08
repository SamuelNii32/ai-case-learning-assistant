namespace Api.Infrastructure;

public sealed record IdempotencyRecord(
    string UserId,
    string IdempotencyKey,
    string RequestFingerprint,
    string Status,
    Guid? UploadId,
    int? StatusCode,
    string? ResponseBody,
    string CreatedAt,
    string UpdatedAt);

public interface IIdempotencyRepository
{
    Task<bool> TryClaimAsync(
        string userId,
        string idempotencyKey,
        string requestFingerprint,
        Guid uploadId,
        CancellationToken cancellationToken = default);

    Task<IdempotencyRecord?> GetAsync(
        string userId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<bool> MarkCompletedAsync(
        string userId,
        string idempotencyKey,
        Guid uploadId,
        int statusCode,
        string responseBody,
        CancellationToken cancellationToken = default);

    Task<bool> MarkFailedAsync(
        string userId,
        string idempotencyKey,
        Guid uploadId,
        int statusCode,
        string responseBody,
        CancellationToken cancellationToken = default);
}

public sealed class SqliteIdempotencyRepository : IIdempotencyRepository
{
    private readonly DatabaseOptions _databaseOptions;

    public SqliteIdempotencyRepository(IConfiguration configuration)
        : this(DatabaseOptions.Load(configuration))
    {
    }

    public SqliteIdempotencyRepository(DatabaseOptions databaseOptions)
    {
        _databaseOptions = databaseOptions;
    }

    public async Task<bool> TryClaimAsync(
        string userId,
        string idempotencyKey,
        string requestFingerprint,
        Guid uploadId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = _databaseOptions.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = @"
INSERT INTO IdempotencyRecords
    (UserId, IdempotencyKey, RequestFingerprint, Status, UploadId, CreatedAt, UpdatedAt)
VALUES
    (@userId, @key, @fingerprint, 'processing', @uploadId, @now, @now)
ON CONFLICT (UserId, IdempotencyKey) DO NOTHING;";
        command.AddWithValue("@userId", userId);
        command.AddWithValue("@key", idempotencyKey);
        command.AddWithValue("@fingerprint", requestFingerprint);
        command.AddWithValue("@uploadId", uploadId.ToString());
        command.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<IdempotencyRecord?> GetAsync(
        string userId,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        await using var connection = _databaseOptions.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT UserId, IdempotencyKey, RequestFingerprint, Status, UploadId, StatusCode,
       ResponseBody, CreatedAt, UpdatedAt
FROM IdempotencyRecords
WHERE UserId = @userId AND IdempotencyKey = @key;";
        command.AddWithValue("@userId", userId);
        command.AddWithValue("@key", idempotencyKey);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new IdempotencyRecord(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : Guid.Parse(reader.GetString(4)),
            reader.IsDBNull(5) ? null : reader.GetInt32(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetString(7),
            reader.GetString(8));
    }

    public Task<bool> MarkCompletedAsync(
        string userId,
        string idempotencyKey,
        Guid uploadId,
        int statusCode,
        string responseBody,
        CancellationToken cancellationToken = default) =>
        MarkTerminalAsync(
            userId,
            idempotencyKey,
            uploadId,
            "completed",
            statusCode,
            responseBody,
            cancellationToken);

    public Task<bool> MarkFailedAsync(
        string userId,
        string idempotencyKey,
        Guid uploadId,
        int statusCode,
        string responseBody,
        CancellationToken cancellationToken = default) =>
        MarkTerminalAsync(
            userId,
            idempotencyKey,
            uploadId,
            "failed",
            statusCode,
            responseBody,
            cancellationToken);

    private async Task<bool> MarkTerminalAsync(
        string userId,
        string idempotencyKey,
        Guid uploadId,
        string status,
        int statusCode,
        string responseBody,
        CancellationToken cancellationToken)
    {
        await using var connection = _databaseOptions.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = @"
UPDATE IdempotencyRecords
SET Status = @status,
    StatusCode = @statusCode,
    ResponseBody = @responseBody,
    UpdatedAt = @updatedAt
WHERE UserId = @userId
  AND IdempotencyKey = @key
  AND UploadId = @uploadId
  AND Status = 'processing';";
        command.AddWithValue("@status", status);
        command.AddWithValue("@statusCode", statusCode);
        command.AddWithValue("@responseBody", responseBody);
        command.AddWithValue("@updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.AddWithValue("@userId", userId);
        command.AddWithValue("@key", idempotencyKey);
        command.AddWithValue("@uploadId", uploadId.ToString());

        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
