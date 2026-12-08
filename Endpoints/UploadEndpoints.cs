using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Api.Extensions;
using Api.Infrastructure;
using Api.Services;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;

namespace Api.Endpoints;

public static class UploadEndpoints
{
    private const int MaximumIdempotencyKeyLength = 128;
    private static readonly JsonSerializerOptions ResponseJsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapUploadEndpoints(
        this IEndpointRouteBuilder app)
    {


        // POST /uploads
        app.MapPost("/uploads", (HttpRequest request, HttpContext context, IUploadProcessingService processingService, IIdempotencyRepository idempotencyRepository, IdempotencyRecoveryVerifier recoveryVerifier) =>
            HandlePostUploadAsync(request, context, processingService, idempotencyRepository, recoveryVerifier))
        .Accepts<IFormFile>("multipart/form-data")
        .RequireRateLimiting("Upload")
        .Produces(StatusCodes.Status201Created)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status415UnsupportedMediaType);

        // GET /uploads/{id}/summary — reads from ABSOLUTE path
        app.MapGet("/uploads/{uploadId:guid}/summary", async (Guid uploadId, HttpContext ctx, IDocumentStorage storage, IUploadRepository uploads) =>
        {
            var me = ctx.GetCurrentUserId();
            if (string.IsNullOrWhiteSpace(me)) return Results.Unauthorized();
            if (!await uploads.CanAccessAsync(uploadId, me, ctx.RequestAborted)) return Results.NotFound();

            var json = await storage.ReadTextAsync(uploadId, ".summary.json", ctx.RequestAborted);
            if (json is null) return Results.NotFound();
            return Results.Text(json, "application/json");
        });

        app.MapPost("/uploads/{uploadId:guid}/layout/analyze", async (Guid uploadId, HttpContext ctx, IWebHostEnvironment env, IDocumentStorage storage, IUploadRepository uploads) =>
        {
            var me = ctx.GetCurrentUserId();
            if (string.IsNullOrWhiteSpace(me)) return Results.Unauthorized();
            if (!await uploads.CanAccessAsync(uploadId, me, ctx.RequestAborted)) return Results.NotFound(new { error = "PDF not found" });

            if (!await storage.PdfExistsAsync(uploadId, ctx.RequestAborted)) return Results.NotFound(new { error = "PDF not found" });

            var manifest = await DocumentLayoutAnalyzer.AnalyzeAndSaveAsync(uploadId, storage, ctx.RequestAborted);
            return Results.Json(manifest);
        });

        app.MapGet("/uploads/{uploadId:guid}/layout", async (Guid uploadId, HttpContext ctx, IDocumentStorage storage, IUploadRepository uploads) =>
        {
            var me = ctx.GetCurrentUserId();
            if (string.IsNullOrWhiteSpace(me)) return Results.Unauthorized();
            if (!await uploads.CanAccessAsync(uploadId, me, ctx.RequestAborted)) return Results.NotFound(new { error = "layout not found" });

            var json = await storage.ReadTextAsync(uploadId, ".layout.json", ctx.RequestAborted);
            if (json is null) return Results.NotFound(new { error = "layout not found" });
            return Results.Text(json, "application/json");
        });

        // GET /cases — per-user list of uploads
        app.MapGet("/cases", async (HttpContext ctx, IDocumentStorage storage, IUploadRepository uploads) =>
        {
            // 1) Get current userId from JWT middleware
            var userId = ctx.GetCurrentUserId();
            if (string.IsNullOrWhiteSpace(userId))
            {
                // Should not normally happen because of auth middleware,
                // but this keeps things explicit.
                return Results.Unauthorized();
            }

            var allowedUploadIds = await uploads.GetOwnedUploadIdsAsync(userId, ctx.RequestAborted);

            // 3) Scan uploads folder as before, but filter to this user's UploadIds
            var cases = new List<CaseDto>();

            await foreach (var summaryFile in storage.EnumerateSummariesAsync(ctx.RequestAborted))
            {
                try
                {
                    using var doc = JsonDocument.Parse(summaryFile.Json);
                    var root = doc.RootElement;

                    string id = root.TryGetProperty("uploadId", out var pid)
                        ? (pid.ValueKind == JsonValueKind.String ? pid.GetString()! : pid.ToString())
                        : "";
                    if (string.IsNullOrWhiteSpace(id)) continue;

                    // ?? New: if this upload does NOT belong to the current user, skip it
                    if (!allowedUploadIds.Contains(id))
                        continue;

                    string name = root.TryGetProperty("fileName", out var pn) ? (pn.GetString() ?? "") : "";
                    int pages = root.TryGetProperty("pages", out var pp) && pp.TryGetInt32(out var p) ? p : 0;
                    double sizeMB = root.TryGetProperty("fileSizeMB", out var ps) && ps.TryGetDouble(out var s) ? s : 0.0;

                    int images = 0;
                    if (root.TryGetProperty("counts", out var counts) && counts.TryGetProperty("images", out var ci))
                        ci.TryGetInt32(out images);

                    string uploadedAt = root.TryGetProperty("uploadedAt", out var pu) && pu.ValueKind == JsonValueKind.String
                        ? (pu.GetString() ?? "")
                        : summaryFile.LastModifiedUtc.ToString("o");

                    cases.Add(new CaseDto(id, name, pages, images, sizeMB, uploadedAt));
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[CASES] Skipping '{summaryFile.UploadId}': {ex.GetType().Name} - {ex.Message}");
                }
            }

            var ordered = cases
                .OrderByDescending(c => DateTime.TryParse(c.UploadedAt, out var dt) ? dt : DateTime.MinValue)
                .ToList();

            return Results.Json(ordered);
        });

        // GET/HEAD /uploads/{id}.pdf — serves from ABSOLUTE path (use Results.File)
        app.MapMethods("/uploads/{uploadId:guid}.pdf", new[] { "GET", "HEAD" }, async (Guid uploadId, HttpContext ctx, IDocumentStorage storage, IUploadRepository uploads) =>
        {
            try
            {
                var me = ctx.GetCurrentUserId();
                if (string.IsNullOrWhiteSpace(me)) return Results.Unauthorized();
                if (!await uploads.CanAccessAsync(uploadId, me, ctx.RequestAborted)) return Results.NotFound();

                var path = await storage.GetPdfPathAsync(uploadId, ctx.RequestAborted);
                if (path is null) return Results.NotFound();
                return Results.File(path, "application/pdf", enableRangeProcessing: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[PDF GET] {uploadId} failed: {ex.GetType().Name} - {ex.Message}");
                return Results.StatusCode(500);
            }
        });


        return app;
    }

    public static async Task<IResult> HandlePostUploadAsync(
        HttpRequest request,
        HttpContext context,
        IUploadProcessingService uploadProcessingService)
    {
        return await HandlePostUploadAsync(request, context, uploadProcessingService, idempotencyRepository: null, recoveryVerifier: null);
    }

    public static async Task<IResult> HandlePostUploadAsync(
        HttpRequest request,
        HttpContext context,
        IUploadProcessingService uploadProcessingService,
        IIdempotencyRepository? idempotencyRepository)
    {
        return await HandlePostUploadAsync(request, context, uploadProcessingService, idempotencyRepository, recoveryVerifier: null);
    }

    public static async Task<IResult> HandlePostUploadAsync(
        HttpRequest request,
        HttpContext context,
        IUploadProcessingService uploadProcessingService,
        IIdempotencyRepository? idempotencyRepository,
        IdempotencyRecoveryVerifier? recoveryVerifier)
    {
        var ownerId = context.GetCurrentUserId();
        if (string.IsNullOrWhiteSpace(ownerId))
        {
            return Results.Unauthorized();
        }

        if (!request.HasFormContentType)
        {
            return Results.BadRequest(new { error = "Use multipart/form-data with a file field named 'file'." });
        }

        IFormCollection form;
        try
        {
            form = await request.ReadFormAsync(context.RequestAborted);
        }
        catch (InvalidDataException)
        {
            return Results.BadRequest(new { error = "The multipart upload could not be read or exceeds the configured size limit." });
        }

        var file = form.Files.GetFile("file");
        if (file is null)
        {
            return Results.BadRequest(new { error = "The multipart field 'file' is required." });
        }

        if (file.Length == 0)
        {
            return Results.BadRequest(new { error = "The multipart field 'file' must contain a non-empty PDF." });
        }

        if (!TryGetIdempotencyKey(request, out var idempotencyKey, out var idempotencyError))
        {
            return Results.BadRequest(new { error = idempotencyError });
        }

        if (idempotencyKey is null)
        {
            var unkeyedResult = await uploadProcessingService.ProcessAsync(ownerId, file, context.RequestAborted);
            return ToUploadResult(unkeyedResult);
        }

        if (idempotencyRepository is null)
        {
            throw new InvalidOperationException("Idempotency persistence is required for an upload with an Idempotency-Key header.");
        }

        var requestFingerprint = await ComputeRequestFingerprintAsync(file, context.RequestAborted);
        var uploadId = Guid.NewGuid();
        var claimed = await idempotencyRepository.TryClaimAsync(
            ownerId,
            idempotencyKey,
            requestFingerprint,
            uploadId,
            context.RequestAborted);

        if (!claimed)
        {
            var existing = await idempotencyRepository.GetAsync(ownerId, idempotencyKey, context.RequestAborted);
            if (existing is null)
            {
                throw new InvalidOperationException("The existing idempotency claim could not be loaded.");
            }

            if (!string.Equals(existing.RequestFingerprint, requestFingerprint, StringComparison.Ordinal))
            {
                return Results.Conflict(new { error = "The Idempotency-Key was already used for a different upload." });
            }

            if (existing.Status is "completed" or "failed"
                && existing.StatusCode is int statusCode
                && existing.ResponseBody is not null)
            {
                var location = existing.Status == "completed" && existing.UploadId is Guid completedUploadId
                    ? $"/uploads/{completedUploadId}/summary"
                    : null;
                return new StoredJsonResult(statusCode, existing.ResponseBody, location);
            }

            if (existing.Status == "processing" && recoveryVerifier is not null)
            {
                var verification = await recoveryVerifier.VerifyAsync(existing, context.RequestAborted);
                if (verification.Status == IdempotencyRecoveryStatus.VerifiedComplete
                    && verification.UploadId is Guid recoveredUploadId)
                {
                    var recoveredBody = JsonSerializer.Serialize(new { uploadId = recoveredUploadId }, ResponseJsonOptions);
                    var recovered = await idempotencyRepository.MarkCompletedAsync(
                        ownerId,
                        idempotencyKey,
                        recoveredUploadId,
                        StatusCodes.Status201Created,
                        recoveredBody,
                        CancellationToken.None);
                    if (recovered)
                    {
                        return new StoredJsonResult(
                            StatusCodes.Status201Created,
                            recoveredBody,
                            $"/uploads/{recoveredUploadId}/summary");
                    }
                }
            }

            return Results.Conflict(new { error = "An upload with this Idempotency-Key is already processing." });
        }

        UploadProcessingResult result;
        try
        {
            result = await uploadProcessingService.ProcessAsync(ownerId, file, uploadId, context.RequestAborted);
        }
        catch (Exception)
        {
            const string failureBody = "{\"error\":\"Upload processing failed.\"}";
            await idempotencyRepository.MarkFailedAsync(
                ownerId,
                idempotencyKey,
                uploadId,
                StatusCodes.Status500InternalServerError,
                failureBody,
                CancellationToken.None);
            return new StoredJsonResult(StatusCodes.Status500InternalServerError, failureBody);
        }

        if (result.Succeeded)
        {
            if (result.UploadId != uploadId)
            {
                const string failureBody = "{\"error\":\"Upload processing failed.\"}";
                await idempotencyRepository.MarkFailedAsync(
                    ownerId,
                    idempotencyKey,
                    uploadId,
                    StatusCodes.Status500InternalServerError,
                    failureBody,
                    CancellationToken.None);
                return new StoredJsonResult(StatusCodes.Status500InternalServerError, failureBody);
            }

            var responseBody = JsonSerializer.Serialize(new { uploadId }, ResponseJsonOptions);
            var completed = await idempotencyRepository.MarkCompletedAsync(
                ownerId,
                idempotencyKey,
                uploadId,
                StatusCodes.Status201Created,
                responseBody,
                CancellationToken.None);
            if (!completed)
            {
                throw new InvalidOperationException("The completed upload outcome could not be persisted.");
            }

            return new StoredJsonResult(StatusCodes.Status201Created, responseBody, $"/uploads/{uploadId}/summary");
        }

        var errorBody = new
        {
            error = result.Error,
            maxBytes = result.MaxBytes,
            pages = result.Pages,
            maxPages = result.MaxPages
        };

        var rejectionStatus = result.RejectionReason == UploadRejectionReason.UnsupportedMediaType
            ? StatusCodes.Status415UnsupportedMediaType
            : StatusCodes.Status400BadRequest;
        var rejectionBody = JsonSerializer.Serialize(errorBody, ResponseJsonOptions);
        var failed = await idempotencyRepository.MarkFailedAsync(
            ownerId,
            idempotencyKey,
            uploadId,
            rejectionStatus,
            rejectionBody,
            CancellationToken.None);
        if (!failed)
        {
            throw new InvalidOperationException("The rejected upload outcome could not be persisted.");
        }

        return new StoredJsonResult(rejectionStatus, rejectionBody);
    }

    private static IResult ToUploadResult(UploadProcessingResult result)
    {
        if (result.Succeeded && result.UploadId is Guid uploadId)
        {
            return Results.Created($"/uploads/{uploadId}/summary", new { uploadId });
        }

        var errorBody = new
        {
            error = result.Error,
            maxBytes = result.MaxBytes,
            pages = result.Pages,
            maxPages = result.MaxPages
        };

        return result.RejectionReason == UploadRejectionReason.UnsupportedMediaType
            ? Results.Json(errorBody, statusCode: StatusCodes.Status415UnsupportedMediaType)
            : Results.BadRequest(errorBody);
    }

    private static bool TryGetIdempotencyKey(HttpRequest request, out string? key, out string? error)
    {
        key = null;
        error = null;
        if (!request.Headers.TryGetValue("Idempotency-Key", out var values))
        {
            return true;
        }

        if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]) || values[0]!.Length > MaximumIdempotencyKeyLength)
        {
            error = $"Idempotency-Key header must contain one nonempty value of at most {MaximumIdempotencyKeyLength} characters.";
            return false;
        }

        key = values[0]!;
        return true;
    }

    private static async Task<string> ComputeRequestFingerprintAsync(IFormFile file, CancellationToken cancellationToken)
    {
        var fileName = Encoding.UTF8.GetBytes(file.FileName);
        var fileNameLength = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(fileNameLength, fileName.Length);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(fileNameLength);
        hash.AppendData(fileName);
        await using var stream = file.OpenReadStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) != 0)
        {
            hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private sealed class StoredJsonResult(int statusCode, string responseBody, string? location = null) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = statusCode;
            httpContext.Response.ContentType = "application/json; charset=utf-8";
            if (location is not null)
            {
                httpContext.Response.Headers.Location = location;
            }

            await httpContext.Response.WriteAsync(responseBody, httpContext.RequestAborted);
        }
    }
}
