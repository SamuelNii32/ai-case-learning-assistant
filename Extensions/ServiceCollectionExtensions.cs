using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using OpenAI.Chat;
using OpenAI;
using System;
using System.ClientModel;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Api.Infrastructure;
using Api.Services;
using Microsoft.OpenApi;
using StackExchange.Redis;
using Microsoft.AspNetCore.DataProtection;

namespace Api.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddAppServices(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment,
        AuthSettings authSettings,
        Auth0BffSettings auth0Settings)
    {
        // Read OpenAI config (API key + models)
        var openAiApiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY")
            ?? throw new InvalidOperationException("OPENAI_API_KEY not set.");
        var chatApiKey = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY") ?? openAiApiKey;
        var chatEndpoint = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY") is not null
            ? new Uri(Environment.GetEnvironmentVariable("OPENROUTER_BASE_URL") ?? "https://openrouter.ai/api/v1")
            : (Uri?)null;
        // Answer model: big brain for actual answers (default gpt-5.1)
        var answerModel = Environment.GetEnvironmentVariable("OPENAI_ANSWER_MODEL")
            ?? "gpt-5.1";
        Console.WriteLine($"[AI] Chat provider: {(chatEndpoint is null ? "openai" : "openrouter")}; model: {answerModel}; embeddings: openai");

        // OpenAI Chat client for answers (we'll also new up a separate client for the classifier later)
        services.AddSingleton<ChatClient>(_ =>
        {
            var options = chatEndpoint is null ? null : new OpenAIClientOptions { Endpoint = chatEndpoint };
            return options is null
                ? new ChatClient(model: answerModel, chatApiKey)
                : new ChatClient(answerModel, new ApiKeyCredential(chatApiKey), options);
        });

        AddDocumentStorage(services, configuration);
        services.AddSingleton(DatabaseOptions.Load(configuration));
        services.AddSingleton(UploadProcessingOptions.Load(configuration));
        services.AddSingleton<IUploadPdfAnalyzer, UploadPdfAnalyzer>();
        services.AddSingleton<IUploadProcessingService, UploadProcessingService>();
        services.AddSingleton<IUploadRepository>(_ => new SqliteUploadRepository(configuration));
        services.AddSingleton<IIdempotencyRepository>(_ => new SqliteIdempotencyRepository(configuration));
        services.AddSingleton<IdempotencyRecoveryVerifier>();
        services.AddSingleton<IUserRepository, SqliteUserRepository>();
        services.AddSingleton<IUserIdentityRepository, UserIdentityRepository>();
        services.AddSingleton<ISessionRepository, SqliteSessionRepository>();
        services.AddSingleton<IMessageRepository, SqliteMessageRepository>();
        services.AddSingleton<IClassRepository, SqliteClassRepository>();
        services.AddSingleton<ITutorRepository, SqliteTutorRepository>();
        services.AddSingleton<IBackgroundTaskQueue, BackgroundTaskQueue>();
        services.AddSingleton<IndexJobStore>();
        services.AddSingleton<IIndexJobQueue>(sp => sp.GetRequiredService<IndexJobStore>());
        services.AddSingleton<IndexingService>();
        services.AddCasePilotObservability(configuration, CasePilotTelemetry.ServiceName);

        services.AddCasePilotDataProtection(configuration, environment, auth0Settings.Enabled);

        if (ShouldRunBackgroundWorker(configuration))
        {
            services.AddHostedService<IndexJobWorkerHostedService>();
        }

        services
            .AddAuthentication("Bearer").AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;

                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateIssuerSigningKey = true,
                    ValidateLifetime = true,

                    ValidIssuer = authSettings.JwtIssuer,
                    ValidAudience = authSettings.JwtAudience,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(authSettings.JwtSecret)),
                    ClockSkew = TimeSpan.FromMinutes(1)
                };
            });

        services.AddAuthorization(options =>
        {
            options.AddPolicy("InstructorOnly", p => p.RequireClaim("role", "instructor"));
            options.AddPolicy("StudentOnly", p => p.RequireClaim("role", "student"));
            options.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();
        });

        var healthChecks = services.AddHealthChecks()
            .AddCheck<DatabaseHealthCheck>("database", tags: new[] { "ready" })
            .AddCheck<IndexQueueHealthCheck>("index_queue", tags: new[] { "ready" });

        var redisConnectionString = Environment.GetEnvironmentVariable("REDIS_CONNECTION_STRING")
            ?? configuration["Redis:ConnectionString"];
        if (!string.IsNullOrWhiteSpace(redisConnectionString))
        {
            services.AddSingleton<IConnectionMultiplexer>(_ =>
            {
                var options = RedisConnectionOptions.Parse(
                    redisConnectionString,
                    abortOnConnectFail: false,
                    clientName: "casepilot-api");
                return ConnectionMultiplexer.Connect(options);
            });
            services.AddSingleton<RedisRateLimiter>();
            healthChecks.AddCheck<RedisHealthCheck>("redis", tags: new[] { "ready" });
        }

        // Swagger (optional)
        services.AddEndpointsApiExplorer();
        services.AddSwaggerGen(c =>
        {
            c.SwaggerDoc("v1", new OpenApiInfo
            {
                Title = "Ingestion API",
                Version = "v1",
                Description = "Case learning and supervision API."
            });
        });

        services.AddCors(options =>
        {
            options.AddPolicy("FrontendDev", p => p
                .SetIsOriginAllowed(origin =>
                {
                    if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
                    if (uri.Scheme is not ("http" or "https")) return false;
                    if (uri.Host is "localhost" or "127.0.0.1" or "ai-case-learning-assistant.vercel.app") return true;
                    return uri.Host.EndsWith(".vercel.app", StringComparison.OrdinalIgnoreCase)
                        && uri.Host.StartsWith("ai-case-learning-assistant-", StringComparison.OrdinalIgnoreCase);
                })
                .AllowAnyHeader()
                .AllowAnyMethod()
                .AllowCredentials());
        });

        var maxUploadBytes = GetLong(configuration, "MAX_UPLOAD_BYTES", "Upload:MaxBytes", 25L * 1024L * 1024L);

        services.Configure<FormOptions>(options =>
        {
            options.MultipartBodyLengthLimit = maxUploadBytes;
            options.ValueLengthLimit = 1024 * 1024;
            options.MultipartHeadersLengthLimit = 64 * 1024;
        });

        var uploadRateLimit = UploadRateLimitSettings.Load(configuration, environment);
        var globalRateLimit = GlobalRateLimitSettings.Load(configuration, environment);
        services.AddSingleton(uploadRateLimit);
        services.AddSingleton(globalRateLimit);

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            options.OnRejected = async (context, cancellationToken) =>
            {
                var httpContext = context.HttpContext;
                var endpoint = httpContext.GetEndpoint();
                var policyName = endpoint is null ? "global" : (endpoint.DisplayName ?? "endpoint");
                var partition = GetClientPartitionKey(httpContext);
                var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfterValue)
                    ? retryAfterValue.ToString()
                    : "unknown";

                var logger = httpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("RateLimiterDiagnostics");

                logger.LogWarning(
                    "Rate limiter rejected request. limiter={LimiterName} path={Path} method={Method} partition={Partition} retryAfter={RetryAfter} userAuthenticated={UserAuthenticated} endpoint={Endpoint} tokenLimit={TokenLimit} tokensPerPeriod={TokensPerPeriod}",
                    policyName,
                    httpContext.Request.Path.Value ?? "<unknown>",
                    httpContext.Request.Method,
                    partition,
                    retryAfter,
                    httpContext.User?.Identity?.IsAuthenticated == true,
                    endpoint?.DisplayName ?? "none",
                    globalRateLimit.PermitLimit,
                    globalRateLimit.PermitLimit);

                await Task.CompletedTask;
            };

            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
            {
                var key = GetClientPartitionKey(ctx);
                return RateLimitPartition.GetTokenBucketLimiter(key, _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = globalRateLimit.PermitLimit,
                    TokensPerPeriod = globalRateLimit.PermitLimit,
                    ReplenishmentPeriod = globalRateLimit.Window,
                    QueueLimit = 20,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    AutoReplenishment = true
                });
            });

            options.AddPolicy("Auth", ctx =>
                RateLimitPartition.GetFixedWindowLimiter(GetClientIp(ctx), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                }));

            options.AddPolicy("Upload", ctx =>
                RateLimitPartition.GetFixedWindowLimiter(GetClientPartitionKey(ctx), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = uploadRateLimit.PermitLimit,
                    Window = uploadRateLimit.Window,
                    QueueLimit = 0
                }));

            options.AddPolicy("Ai", ctx =>
                RateLimitPartition.GetTokenBucketLimiter(GetClientPartitionKey(ctx), _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = 30,
                    TokensPerPeriod = 30,
                    ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                    QueueLimit = 5,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    AutoReplenishment = true
                }));
        });

        return services;
    }

    public static IServiceCollection AddIndexWorkerServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAI_API_KEY")))
        {
            throw new InvalidOperationException("OPENAI_API_KEY must be configured for the index worker.");
        }

        AddDocumentStorage(services, configuration);
        services.AddSingleton(DatabaseOptions.Load(configuration));
        services.AddSingleton<IndexJobStore>();
        services.AddSingleton<IndexingService>();
        services.AddCasePilotObservability(configuration, "casepilot-index-worker");
        services.AddHostedService<IndexJobWorkerHostedService>();
        return services;
    }

    private static void AddDocumentStorage(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IDocumentStorage>(sp =>
        {
            var configuredProvider = Environment.GetEnvironmentVariable("DOCUMENT_STORAGE_PROVIDER")
                ?? configuration["DocumentStorage:Provider"];
            // Local disk is ephemeral on App Service. If blob credentials are
            // present in production, prefer durable storage even when the
            // provider flag was omitted during deployment.
            var provider = (configuredProvider
                ?? (string.Equals(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"), "Production", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AZURE_STORAGE_CONNECTION_STRING"))
                    ? "azureblob"
                    : "local")).Trim().ToLowerInvariant();

            return provider switch
            {
                "local" => ActivatorUtilities.CreateInstance<LocalDocumentStorage>(sp),
                "azureblob" => ActivatorUtilities.CreateInstance<AzureBlobDocumentStorage>(sp),
                _ => throw new InvalidOperationException($"Unsupported DOCUMENT_STORAGE_PROVIDER '{provider}'.")
            };
        });
    }

    private static long GetLong(IConfiguration configuration, string envName, string configKey, long fallback)
    {
        var raw = Environment.GetEnvironmentVariable(envName) ?? configuration[configKey];
        return long.TryParse(raw, out var value) && value > 0 ? value : fallback;
    }

    private static bool ShouldRunBackgroundWorker(IConfiguration configuration)
    {
        var raw = Environment.GetEnvironmentVariable("RUN_BACKGROUND_WORKER")
            ?? configuration["BackgroundWorker:Enabled"];

        return raw is null || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetClientPartitionKey(HttpContext ctx)
    {
        var userId = ctx.User?.FindFirst("sub")?.Value;
        return string.IsNullOrWhiteSpace(userId) ? GetClientIp(ctx) : $"user:{userId}";
    }

    private static string GetClientIp(HttpContext ctx)
    {
        return $"ip:{ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
    }
}
