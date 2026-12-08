using System.Text;
using System.Text.Json;
using Api.Endpoints;
using Api.Infrastructure;
using Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IngestionApi.Tests;

public sealed class UploadIdempotencyEndpointTests
{
    [Fact]
    public async Task UploadWithoutIdempotencyKeyPreservesLegacyBehavior()
    {
        var processor = new RecordingProcessor();
        var repository = new InMemoryIdempotencyRepository();
        var context = CreateContext("case.pdf", "%PDF-legacy");

        var result = await UploadEndpoints.HandlePostUploadAsync(context.Request, context, processor, repository);
        await result.ExecuteAsync(context);

        Assert.Equal(StatusCodes.Status201Created, context.Response.StatusCode);
        Assert.Equal(1, processor.CallCount);
        Assert.Null(repository.Record);
    }

    [Fact]
    public async Task MatchingKeyAndContentReplayTheOriginalCreatedResponse()
    {
        var processor = new RecordingProcessor();
        var repository = new InMemoryIdempotencyRepository();
        var first = CreateContext("case.pdf", "%PDF-same", "retry-key");

        var firstResult = await UploadEndpoints.HandlePostUploadAsync(first.Request, first, processor, repository);
        await firstResult.ExecuteAsync(first);
        var firstBody = await ReadBodyAsync(first);

        var retry = CreateContext("case.pdf", "%PDF-same", "retry-key");
        var retryResult = await UploadEndpoints.HandlePostUploadAsync(retry.Request, retry, processor, repository);
        await retryResult.ExecuteAsync(retry);

        Assert.Equal(StatusCodes.Status201Created, retry.Response.StatusCode);
        Assert.Equal(firstBody, await ReadBodyAsync(retry));
        Assert.Equal(1, processor.CallCount);
        Assert.Equal("completed", repository.Record?.Status);
        Assert.Equal($"/uploads/{repository.Record?.UploadId}/summary", retry.Response.Headers.Location);
    }

    [Fact]
    public async Task ReusingAKeyForDifferentContentIsRejectedBeforeProcessing()
    {
        var processor = new RecordingProcessor();
        var repository = new InMemoryIdempotencyRepository();
        var first = CreateContext("case.pdf", "%PDF-one", "shared-key");
        var firstResult = await UploadEndpoints.HandlePostUploadAsync(first.Request, first, processor, repository);
        await firstResult.ExecuteAsync(first);

        var retry = CreateContext("case.pdf", "%PDF-two", "shared-key");
        var retryResult = await UploadEndpoints.HandlePostUploadAsync(retry.Request, retry, processor, repository);
        await retryResult.ExecuteAsync(retry);

        Assert.Equal(StatusCodes.Status409Conflict, retry.Response.StatusCode);
        Assert.Equal(1, processor.CallCount);
    }

    [Fact]
    public async Task InvalidIdempotencyKeyIsRejectedBeforeProcessing()
    {
        var processor = new RecordingProcessor();
        var context = CreateContext("case.pdf", "%PDF", "");

        var result = await UploadEndpoints.HandlePostUploadAsync(
            context.Request,
            context,
            processor,
            new InMemoryIdempotencyRepository());
        await result.ExecuteAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Equal(0, processor.CallCount);
    }

    [Fact]
    public async Task UnexpectedProcessingFailureIsStoredAndReplayed()
    {
        var processor = new ThrowingProcessor();
        var repository = new InMemoryIdempotencyRepository();
        var first = CreateContext("case.pdf", "%PDF", "failure-key");

        var firstResult = await UploadEndpoints.HandlePostUploadAsync(first.Request, first, processor, repository);
        await firstResult.ExecuteAsync(first);
        var firstBody = await ReadBodyAsync(first);

        var retry = CreateContext("case.pdf", "%PDF", "failure-key");
        var retryResult = await UploadEndpoints.HandlePostUploadAsync(retry.Request, retry, processor, repository);
        await retryResult.ExecuteAsync(retry);

        Assert.Equal(StatusCodes.Status500InternalServerError, first.Response.StatusCode);
        Assert.Equal(StatusCodes.Status500InternalServerError, retry.Response.StatusCode);
        Assert.Equal(firstBody, await ReadBodyAsync(retry));
        Assert.Equal(1, processor.CallCount);
        Assert.Equal("failed", repository.Record?.Status);
    }

    private static DefaultHttpContext CreateContext(string fileName, string contents, string? idempotencyKey = null)
    {
        var bytes = Encoding.UTF8.GetBytes(contents);
        var file = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = "application/pdf"
        };
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider()
        };
        context.Items["userId"] = "user-1";
        context.Request.ContentType = "multipart/form-data; boundary=test";
        context.Request.Form = new FormCollection(
            new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(),
            new FormFileCollection { file });
        if (idempotencyKey is not null)
        {
            context.Request.Headers["Idempotency-Key"] = idempotencyKey;
        }
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<string> ReadBodyAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    private sealed class RecordingProcessor : IUploadProcessingService
    {
        public int CallCount { get; private set; }

        public Task<UploadProcessingResult> ProcessAsync(string ownerId, IFormFile file, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(UploadProcessingResult.Created(Guid.NewGuid()));
        }

        public Task<UploadProcessingResult> ProcessAsync(string ownerId, IFormFile file, Guid uploadId, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(UploadProcessingResult.Created(uploadId));
        }
    }

    private sealed class ThrowingProcessor : IUploadProcessingService
    {
        public int CallCount { get; private set; }

        public Task<UploadProcessingResult> ProcessAsync(string ownerId, IFormFile file, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected upload failure.");

        public Task<UploadProcessingResult> ProcessAsync(string ownerId, IFormFile file, Guid uploadId, CancellationToken cancellationToken = default)
        {
            CallCount++;
            throw new InvalidOperationException("Unexpected upload failure.");
        }
    }

    private sealed class InMemoryIdempotencyRepository : IIdempotencyRepository
    {
        public IdempotencyRecord? Record { get; private set; }

        public Task<bool> TryClaimAsync(string userId, string idempotencyKey, string requestFingerprint, Guid uploadId, CancellationToken cancellationToken = default)
        {
            if (Record is not null)
                return Task.FromResult(false);

            var now = DateTimeOffset.UtcNow.ToString("O");
            Record = new IdempotencyRecord(userId, idempotencyKey, requestFingerprint, "processing", uploadId, null, null, now, now);
            return Task.FromResult(true);
        }

        public Task<IdempotencyRecord?> GetAsync(string userId, string idempotencyKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(Record is not null && Record.UserId == userId && Record.IdempotencyKey == idempotencyKey ? Record : null);

        public Task<bool> MarkCompletedAsync(string userId, string idempotencyKey, Guid uploadId, int statusCode, string responseBody, CancellationToken cancellationToken = default) =>
            MarkAsync(userId, idempotencyKey, uploadId, "completed", statusCode, responseBody);

        public Task<bool> MarkFailedAsync(string userId, string idempotencyKey, Guid uploadId, int statusCode, string responseBody, CancellationToken cancellationToken = default) =>
            MarkAsync(userId, idempotencyKey, uploadId, "failed", statusCode, responseBody);

        private Task<bool> MarkAsync(string userId, string key, Guid uploadId, string status, int statusCode, string responseBody)
        {
            if (Record is null || Record.UserId != userId || Record.IdempotencyKey != key || Record.UploadId != uploadId || Record.Status != "processing")
                return Task.FromResult(false);

            Record = Record with { Status = status, StatusCode = statusCode, ResponseBody = responseBody, UpdatedAt = DateTimeOffset.UtcNow.ToString("O") };
            return Task.FromResult(true);
        }
    }
}
