using System.Text.Json;

namespace Api.Infrastructure;

public enum IdempotencyRecoveryStatus
{
    VerifiedComplete,
    Incomplete,
    Inconsistent
}

public sealed record IdempotencyRecoveryVerification(
    IdempotencyRecoveryStatus Status,
    Guid? UploadId,
    IReadOnlyList<string> Issues);

/// <summary>
/// Verifies only durable evidence that an interrupted keyed upload completed.
/// It never creates, deletes, or changes upload artifacts during recovery.
/// </summary>
public sealed class IdempotencyRecoveryVerifier(
    IUploadRepository uploads,
    IDocumentStorage storage,
    IndexJobStore indexJobs)
{
    public async Task<IdempotencyRecoveryVerification> VerifyAsync(
        IdempotencyRecord record,
        CancellationToken cancellationToken = default)
    {
        if (record.UploadId is not Guid uploadId)
        {
            return new IdempotencyRecoveryVerification(
                IdempotencyRecoveryStatus.Inconsistent,
                null,
                ["The idempotency record has no reserved upload ID."]);
        }

        var issues = new List<string>();
        var upload = await uploads.GetByIdAsync(uploadId, cancellationToken);
        if (upload is null)
        {
            issues.Add("Upload metadata is missing.");
        }
        else if (!string.Equals(upload.UserId, record.UserId, StringComparison.Ordinal))
        {
            issues.Add("Upload ownership does not match the idempotency record.");
        }

        if (!await storage.PdfExistsAsync(uploadId, cancellationToken))
        {
            issues.Add("The durable PDF is missing.");
        }

        var summaryJson = await storage.ReadTextAsync(uploadId, DocumentArtifactSuffixes.Summary, cancellationToken);
        if (!SummaryMatchesUpload(summaryJson, uploadId))
        {
            issues.Add("The upload summary is missing, invalid, or belongs to a different upload.");
        }

        var indexJob = await indexJobs.GetAsync(uploadId, cancellationToken);
        if (indexJob is null)
        {
            issues.Add("The index job is missing.");
        }
        else if (!string.Equals(indexJob.RequestedBy, record.UserId, StringComparison.Ordinal))
        {
            issues.Add("The index job owner does not match the idempotency record.");
        }

        var status = issues.Count == 0
            ? IdempotencyRecoveryStatus.VerifiedComplete
            : upload is not null && !string.Equals(upload.UserId, record.UserId, StringComparison.Ordinal)
                ? IdempotencyRecoveryStatus.Inconsistent
                : IdempotencyRecoveryStatus.Incomplete;
        return new IdempotencyRecoveryVerification(status, uploadId, issues);
    }

    private static bool SummaryMatchesUpload(string? json, Guid uploadId)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("uploadId", out var value)
                && value.ValueKind == JsonValueKind.String
                && value.TryGetGuid(out var summaryUploadId)
                && summaryUploadId == uploadId;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
