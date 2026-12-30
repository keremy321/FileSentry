using System.Text;
using System.Threading.RateLimiting;
using FileSentry.Api.Application.Auditing;
using FileSentry.Api.Application.Files;
using FileSentry.Api.Application.Quotas;
using FileSentry.Api.Application.Scanning;
using FileSentry.Api.Application.Storage;
using FileSentry.Api.Infrastructure.Health;
using FileSentry.Api.Infrastructure.Correlation;
using FileSentry.Api.Infrastructure.Options;
using FileSentry.Api.Infrastructure.Scanning;
using FileSentry.Api.Infrastructure.Storage;
using FileSentry.Api.Infrastructure.Telemetry;
using FileSentry.Api.Lite;
using FileSentry.Api.Persistence;
using FileSentry.Api.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// The only place that looks at the mode. Everything below this block is Full.
if (ModeSelection.Choose(builder.Configuration, args, Environment.GetEnvironmentVariables()) == FileSentryMode.Lite)
{
    await LiteApplication.Build(builder).RunAsync();
    return;
}

// Live temporary uploads are protected from storage maintenance in other processes by advisory
// file locks. A process with locking disabled would accept uploads that another process's
// maintenance could not see, so every FileSentry process must run with locking enabled.
if (StorageInspector.IsFileLockingDisabled())
{
    throw new InvalidOperationException(
        "FileSentry requires .NET file locking. Unset DOTNET_SYSTEM_IO_DISABLEFILELOCKING and the "
        + "System.IO.DisableFileLocking runtime switch.");
}

builder.Services.AddControllers();
builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??=
            new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            Description = "Provide a JWT access token using: Bearer {token}"
        };
        document.Components.SecuritySchemes["ServiceApiKey"] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            Name = ServiceAuthenticationDefaults.HeaderName,
            In = ParameterLocation.Header,
            Description = "Provide the externally configured service API key."
        };

        return Task.CompletedTask;
    });
    options.AddOperationTransformer((operation, context, _) =>
    {
        IAuthorizeData[] authorizationData = context.Description.ActionDescriptor.EndpointMetadata
            .OfType<IAuthorizeData>()
            .ToArray();

        if (authorizationData.Length > 0)
        {
            operation.Security ??= [];
            operation.Security.Add(new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference("Bearer", context.Document)] = []
            });

            bool explicitlyJwtOnly = authorizationData.Any(data =>
                data.AuthenticationSchemes?
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Contains(JwtBearerDefaults.AuthenticationScheme, StringComparer.Ordinal)
                == true);
            if (!explicitlyJwtOnly)
            {
                operation.Security.Add(new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference(
                        "ServiceApiKey",
                        context.Document)] = []
                });
            }
        }

        return Task.CompletedTask;
    });
});
builder.Services
    .AddOptions<PostgreSqlOptions>()
    .Configure<IConfiguration>((options, configuration) =>
        options.ConnectionString = configuration.GetConnectionString("PostgreSql") ?? string.Empty)
    .Validate(options => !string.IsNullOrWhiteSpace(options.ConnectionString),
        "The required connection string 'ConnectionStrings:PostgreSql' is missing.")
    .ValidateOnStart();
bool exportsMetrics = !string.IsNullOrEmpty(builder.Configuration[TelemetryOptions.EndpointKey]);
if (exportsMetrics)
{
    // Npgsql adds the pool name to its metrics. The default is the connection string.
    builder.Services.AddSingleton(services => new NpgsqlDataSourceBuilder(
        services.GetRequiredService<IOptions<PostgreSqlOptions>>().Value.ConnectionString)
    {
        Name = "filesentry"
    }.Build());
}

builder.Services.AddDbContext<FileSentryDbContext>((serviceProvider, options) =>
{
    if (exportsMetrics)
    {
        options.UseNpgsql(serviceProvider.GetRequiredService<NpgsqlDataSource>());
    }
    else
    {
        options.UseNpgsql(serviceProvider.GetRequiredService<IOptions<PostgreSqlOptions>>().Value.ConnectionString);
    }
});

builder.Services
    .AddIdentityCore<ApplicationUser>(options =>
    {
        options.User.RequireUniqueEmail = true;

        options.Password.RequiredLength = 12;
        options.Password.RequireUppercase = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireDigit = true;
        options.Password.RequireNonAlphanumeric = true;

        options.Lockout.AllowedForNewUsers = true;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
    })
    .AddSignInManager()
    .AddEntityFrameworkStores<FileSentryDbContext>();

builder.Services
    .AddOptions<ClamAvOptions>()
    .Bind(builder.Configuration.GetSection(ClamAvOptions.SectionName))
    .Validate(options => !string.IsNullOrWhiteSpace(options.Host),
        $"{ClamAvOptions.SectionName}:Host must not be empty.")
    .Validate(options => options.Port is >= 1 and <= 65535,
        $"{ClamAvOptions.SectionName}:Port must be between 1 and 65535.")
    .Validate(options => options.TimeoutSeconds is >= 1 and <= 30,
        $"{ClamAvOptions.SectionName}:TimeoutSeconds must be between 1 and 30.")
    .Validate(options => options.ScanTimeoutSeconds is >= 1 and <= 300,
        $"{ClamAvOptions.SectionName}:ScanTimeoutSeconds must be between 1 and 300.")
    .Validate(options => options.MaximumStreamSizeBytes
            is >= FileIngestionService.MaximumFileSizeBytes and <= 104857600,
        $"{ClamAvOptions.SectionName}:MaximumStreamSizeBytes must be between 10 MiB and 100 MiB.")
    .Validate(options => options.StreamChunkSizeBytes is >= 1024 and <= 1048576
            && options.StreamChunkSizeBytes <= options.MaximumStreamSizeBytes,
        $"{ClamAvOptions.SectionName}:StreamChunkSizeBytes must be between 1 KiB and 1 MiB and not exceed the stream limit.")
    .Validate(options => options.SignatureWarningDays is >= 0 and <= 365,
        $"{ClamAvOptions.SectionName}:SignatureWarningDays must be 0 (disabled) or between 1 and 365.")
    .ValidateOnStart();

builder.Services
    .AddOptions<ScannerWorkerOptions>()
    .Bind(builder.Configuration.GetSection(ScannerWorkerOptions.SectionName))
    .Validate(options => options.MaximumAttempts is >= 1 and <= 10,
        $"{ScannerWorkerOptions.SectionName}:MaximumAttempts must be between 1 and 10.")
    .Validate(options => options.InitialRetryDelaySeconds is >= 1 and <= 3600,
        $"{ScannerWorkerOptions.SectionName}:InitialRetryDelaySeconds must be between 1 and 3600.")
    .Validate(options => options.MaximumRetryDelaySeconds
            is >= 1 and <= 86400
            && options.MaximumRetryDelaySeconds >= options.InitialRetryDelaySeconds,
        $"{ScannerWorkerOptions.SectionName}:MaximumRetryDelaySeconds must be between the initial delay and 86400.")
    .Validate(options => options.StuckJobTimeoutSeconds is >= 2 and <= 86400,
        $"{ScannerWorkerOptions.SectionName}:StuckJobTimeoutSeconds must be between 2 and 86400.")
    .Validate(options => options.PollingIntervalMilliseconds is >= 100 and <= 60000,
        $"{ScannerWorkerOptions.SectionName}:PollingIntervalMilliseconds must be between 100 and 60000.")
    .Validate<IOptions<ClamAvOptions>>(
        (options, clamAvOptions) =>
            options.StuckJobTimeoutSeconds > clamAvOptions.Value.ScanTimeoutSeconds,
        $"{ScannerWorkerOptions.SectionName}:StuckJobTimeoutSeconds must exceed ClamAV:ScanTimeoutSeconds.")
    .ValidateOnStart();

builder.Services
    .AddOptions<JwtOptions>()
    .Bind(builder.Configuration.GetSection(JwtOptions.SectionName))
    .Validate(options => !string.IsNullOrWhiteSpace(options.Issuer),
        $"{JwtOptions.SectionName}:Issuer must not be empty.")
    .Validate(options => !string.IsNullOrWhiteSpace(options.Audience),
        $"{JwtOptions.SectionName}:Audience must not be empty.")
    .Validate(options => Encoding.UTF8.GetByteCount(options.SigningKey ?? string.Empty) >= 32,
        $"{JwtOptions.SectionName}:SigningKey must contain at least 32 bytes.")
    .Validate(options => options.AccessTokenLifetimeMinutes is >= 1 and <= 60,
        $"{JwtOptions.SectionName}:AccessTokenLifetimeMinutes must be between 1 and 60.")
    .ValidateOnStart();

builder.Services
    .AddOptions<ServiceAuthenticationOptions>()
    .Bind(builder.Configuration.GetSection(ServiceAuthenticationOptions.SectionName))
    .Validate(options => !options.Enabled || options.ServiceId != Guid.Empty,
        $"{ServiceAuthenticationOptions.SectionName}:ServiceId must be a non-empty GUID when service authentication is enabled.")
    .Validate(options => !options.Enabled
            || options.ServiceName is { Length: > 0 and <= ServiceAuthenticationOptions.MaximumServiceNameLength }
            && options.ServiceName.All(character =>
                char.IsAsciiLetterOrDigit(character)
                || character is '-' or '_' or '.'),
        $"{ServiceAuthenticationOptions.SectionName}:ServiceName must contain only ASCII letters, digits, '.', '-' or '_' and be at most 64 characters.")
    .Validate(options => !options.Enabled
            || Encoding.UTF8.GetByteCount(options.ApiKey ?? string.Empty)
                >= ServiceAuthenticationOptions.MinimumApiKeyBytes,
        $"{ServiceAuthenticationOptions.SectionName}:ApiKey must contain at least 32 bytes when service authentication is enabled.")
    .Validate(options => !options.Enabled
            || (options.ApiKey?.Length ?? 0)
                <= ServiceAuthenticationOptions.MaximumApiKeyLength,
        $"{ServiceAuthenticationOptions.SectionName}:ApiKey must not exceed 512 characters.")
    .ValidateOnStart();

builder.Services
    .AddOptions<AuthenticationRateLimitOptions>()
    .Bind(builder.Configuration.GetSection(AuthenticationRateLimitOptions.SectionName))
    .Validate(options => options.PermitLimit is >= 1 and <= 1000,
        $"{AuthenticationRateLimitOptions.SectionName}:PermitLimit must be between 1 and 1000.")
    .Validate(options => options.WindowSeconds is >= 1 and <= 3600,
        $"{AuthenticationRateLimitOptions.SectionName}:WindowSeconds must be between 1 and 3600.")
    .ValidateOnStart();

builder.Services
    .AddOptions<UploadRateLimitOptions>()
    .Bind(builder.Configuration.GetSection(UploadRateLimitOptions.SectionName))
    .Validate(options => options.PermitLimit is >= 1 and <= 1000,
        $"{UploadRateLimitOptions.SectionName}:PermitLimit must be between 1 and 1000.")
    .Validate(options => options.WindowSeconds is >= 1 and <= 3600,
        $"{UploadRateLimitOptions.SectionName}:WindowSeconds must be between 1 and 3600.")
    .ValidateOnStart();

builder.Services
    .AddOptions<UploadLimitOptions>()
    .Bind(
        builder.Configuration.GetSection(UploadLimitOptions.SectionName),
        // Fail startup on unknown or malformed keys instead of silently running with defaults.
        binder => binder.ErrorOnUnknownConfiguration = true)
    .Validate(options => options.MaximumConcurrentPerOwner is >= 1 and <= 1000,
        $"{UploadLimitOptions.SectionName}:MaximumConcurrentPerOwner must be between 1 and 1000.")
    .Validate(options => options.MaximumReceiveSeconds is >= 10 and <= 3600,
        $"{UploadLimitOptions.SectionName}:MaximumReceiveSeconds must be between 10 and 3600.")
    .ValidateOnStart();

builder.Services
    .AddOptions<StorageOptions>()
    .Bind(builder.Configuration.GetSection(StorageOptions.SectionName))
    .Validate(options => !string.IsNullOrWhiteSpace(options.RootPath),
        $"{StorageOptions.SectionName}:RootPath must not be empty.")
    .ValidateOnStart();

builder.Services
    .AddOptions<StorageQuotaOptions>()
    .Bind(
        builder.Configuration.GetSection(StorageQuotaOptions.SectionName),
        // Fail startup instead of silently dropping malformed or overflowing override values.
        binder => binder.ErrorOnUnknownConfiguration = true)
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<StorageQuotaOptions>, StorageQuotaOptionsValidator>();

builder.Services
    .AddOptions<StorageCapacityOptions>()
    .Bind(
        builder.Configuration.GetSection(StorageCapacityOptions.SectionName),
        // Fail startup on unknown or malformed keys instead of silently running with defaults.
        binder => binder.ErrorOnUnknownConfiguration = true)
    .ValidateOnStart();
builder.Services.AddSingleton<
    IValidateOptions<StorageCapacityOptions>,
    StorageCapacityOptionsValidator>();

builder.Services
    .AddOptions<ScanBacklogOptions>()
    .Bind(
        builder.Configuration.GetSection(ScanBacklogOptions.SectionName),
        // Fail startup on unknown or malformed keys instead of silently running with defaults.
        binder => binder.ErrorOnUnknownConfiguration = true)
    .Validate(options => options.WaitingFileLimit
            is >= 0 and <= ScanBacklogOptions.LargestMaximumWaitingFiles,
        $"{ScanBacklogOptions.SectionName}:MaximumWaitingFiles must be 0 (disabled) or between 1 and {ScanBacklogOptions.LargestMaximumWaitingFiles}.")
    .ValidateOnStart();

builder.Services
    .AddOptions<StorageMaintenanceOptions>()
    .Bind(
        builder.Configuration.GetSection(StorageMaintenanceOptions.SectionName),
        // Fail startup on unknown keys instead of silently running with defaults.
        binder => binder.ErrorOnUnknownConfiguration = true)
    .ValidateOnStart();
builder.Services.AddSingleton<
    IValidateOptions<StorageMaintenanceOptions>,
    StorageMaintenanceOptionsValidator>();

builder.Services
    .AddOptions<TelemetryOptions>()
    .Bind(
        builder.Configuration.GetSection(TelemetryOptions.SectionName),
        // Fail startup on unknown or malformed keys instead of silently running with defaults.
        binder => binder.ErrorOnUnknownConfiguration = true)
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<TelemetryOptions>, TelemetryOptionsValidator>();

builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = FileSentryAuthenticationDefaults.Scheme;
        options.DefaultChallengeScheme = FileSentryAuthenticationDefaults.Scheme;
    })
    .AddPolicyScheme(
        FileSentryAuthenticationDefaults.Scheme,
        FileSentryAuthenticationDefaults.Scheme,
        options => options.ForwardDefaultSelector = context =>
        {
            string authorization = context.Request.Headers.Authorization.ToString();
            if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return JwtBearerDefaults.AuthenticationScheme;
            }

            return context.Request.Headers.ContainsKey(ServiceAuthenticationDefaults.HeaderName)
                ? ServiceAuthenticationDefaults.Scheme
                : JwtBearerDefaults.AuthenticationScheme;
        })
    .AddJwtBearer()
    .AddScheme<AuthenticationSchemeOptions, ServiceApiKeyAuthenticationHandler>(
        ServiceAuthenticationDefaults.Scheme,
        _ => { });
builder.Services
    .AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<IOptions<JwtOptions>>((options, jwtOptionsAccessor) =>
    {
        JwtOptions jwtOptions = jwtOptionsAccessor.Value;
        options.MapInboundClaims = false;
        options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtOptions.Audience,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(jwtOptions.SigningKey)),
            ClockSkew = TimeSpan.FromSeconds(30)
        };
    });
builder.Services.AddAuthorization();

builder.Services.AddRateLimiter();
builder.Services
    .AddOptions<RateLimiterOptions>()
    .Configure<IOptions<AuthenticationRateLimitOptions>, IOptions<UploadRateLimitOptions>>((
        options,
        authenticationOptionsAccessor,
        uploadOptionsAccessor) =>
    {
        AuthenticationRateLimitOptions authenticationRateLimitOptions =
            authenticationOptionsAccessor.Value;
        UploadRateLimitOptions uploadRateLimitOptions = uploadOptionsAccessor.Value;
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.AddPolicy(AuthenticationRateLimitOptions.PolicyName, httpContext =>
            RateLimitPartition.GetFixedWindowLimiter(
                AuthenticationRateLimitOptions.PartitionKey(httpContext.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = authenticationRateLimitOptions.PermitLimit,
                    Window = TimeSpan.FromSeconds(authenticationRateLimitOptions.WindowSeconds),
                    QueueLimit = 0,
                    AutoReplenishment = true
                }));
        options.AddPolicy(UploadRateLimitOptions.PolicyName, httpContext =>
            RateLimitPartition.GetFixedWindowLimiter(
                httpContext.User.FindFirst("sub")?.Value
                    ?? $"anonymous:{AuthenticationRateLimitOptions.PartitionKey(httpContext.Connection.RemoteIpAddress)}",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = uploadRateLimitOptions.PermitLimit,
                    Window = TimeSpan.FromSeconds(uploadRateLimitOptions.WindowSeconds),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 0,
                    AutoReplenishment = true
                }));
        options.OnRejected = async (context, _) =>
        {
            string? policyName = context.HttpContext.GetEndpoint()?
                .Metadata.GetMetadata<EnableRateLimitingAttribute>()?
                .PolicyName;
            bool isUpload = policyName == UploadRateLimitOptions.PolicyName;
            if (isUpload)
            {
                context.HttpContext.RequestServices.GetService<UploadMeasurement>()?.End(
                    UploadOutcome.FromErrorCode("UPLOAD_RATE_LIMITED"));
            }

            await Results.Problem(
                    statusCode: StatusCodes.Status429TooManyRequests,
                    title: isUpload
                        ? "Upload rate limit exceeded"
                        : "Authentication rate limit exceeded",
                    detail: isUpload
                        ? "Too many upload attempts were received."
                        : "Too many authentication attempts were received.",
                    extensions: new Dictionary<string, object?>
                    {
                        ["code"] = isUpload
                            ? "UPLOAD_RATE_LIMITED"
                            : "AUTH_RATE_LIMITED"
                    })
                .ExecuteAsync(context.HttpContext);
        };
    });

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton<SharedDatabaseCheck>();
builder.Services.AddSingleton<StoragePathProvider>();
builder.Services.AddSingleton<FileFormatValidator>();
builder.Services.AddSingleton<StorageQuotaPolicy>();
builder.Services.AddSingleton<IStorageSpaceProbe, StorageSpaceProbe>();
builder.Services.AddSingleton<ITemporarySpaceProbe, TemporarySpaceProbe>();
builder.Services.AddSingleton<RepeatedWarningFilter>();
builder.Services.AddSingleton<StorageCapacityGuard>();
builder.Services.AddSingleton<UnchargedStorageMeasurement>();
builder.Services.AddSingleton<ScanBacklogGuard>();
builder.Services.AddSingleton<ScanSpaceGuard>();
builder.Services.AddSingleton<ClamAvClient>();
builder.Services.AddSingleton<ClamAvSelfTest>();
builder.Services.AddSingleton<IClamAvClient, SelfTestedClamAvClient>();
builder.Services.AddSingleton<ClamAvAvailability>();
builder.Services.AddSingleton<ScanWakeUpSignal>();
builder.Services.AddSingleton<WorkerHealth>();
builder.Services.AddSingleton<ActiveUploadRegistry>();
builder.Services.AddSingleton<OwnerUploadLimiter>();
builder.Services.AddSingleton<IngestionCommitResolver>();
builder.Services.AddScoped<AuditEventWriter>();
builder.Services.AddScoped<StorageQuotaService>();
builder.Services.AddScoped<StorageCapacityService>();
builder.Services.AddScoped<ScanBacklogService>();
builder.Services.AddScoped<FileIngestionService>();
builder.Services.AddScoped<FileAccessService>();
builder.Services.AddScoped<FileScanWorkflowService>();
builder.Services.AddScoped<FileScanProcessor>();
builder.Services.AddScoped<ServiceIdentityProvisioner>();
builder.Services.AddScoped<DatabaseMigrationRunner>();
builder.Services.AddSingleton<StorageIdentityGate>();
builder.Services.AddScoped<StorageIdentityReader>();
builder.Services.AddScoped<StorageIdentityStartup>();
builder.Services.AddScoped<StorageAcceptCommand>();
builder.Services.AddSingleton<DocumentCheckCommand>();
builder.Services.AddSingleton<StorageUseLock>();
builder.Services.AddScoped<StorageReconciler>();
builder.Services.AddScoped<StorageRetentionService>();
builder.Services.AddScoped<StorageMaintenanceRunner>();
builder.Services.AddSingleton<StorageMaintenanceMetrics>();
builder.Services.AddSingleton<StorageMaintenanceState>();
builder.Services.AddSingleton<FileSentryMeter>();
builder.Services.AddSingleton<SignatureMonitor>();
if (exportsMetrics)
{
    // Before the other services, so that it stops after them and sends their last values.
    builder.Services.AddHostedService<MetricExportService>();
    builder.Services.AddSingleton<SampledMetrics>();
    builder.Services.AddSingleton<DatabaseSampler>();
    builder.Services.AddHostedService(services => services.GetRequiredService<DatabaseSampler>());
    builder.Services.AddScoped<UploadMeasurement>();
    builder.Services.AddSingleton<UploadMetrics>();
    builder.Services.AddSingleton<ScanMetrics>();
    builder.Services.AddSingleton<ClamAvSelfTestMetrics>();
    builder.Services.AddSingleton<StorageSpaceSampler>();
    builder.Services.AddHostedService(services => services.GetRequiredService<StorageSpaceSampler>());
}

// Before the services that use storage, so that it stops after them.
builder.Services.AddHostedService(services => services.GetRequiredService<StorageUseLock>());
builder.Services.AddHostedService(services => services.GetRequiredService<UnchargedStorageMeasurement>());
builder.Services.AddHostedService<WorkerWatchdog>();
builder.Services.AddHostedService<FileScannerBackgroundService>();
builder.Services.AddHostedService<StorageMaintenanceBackgroundService>();
builder.Services.AddHostedService(services => services.GetRequiredService<SignatureMonitor>());

builder.Services.AddSingleton<SharedReadiness>();
builder.Services
    .AddHealthChecks()
    .AddCheck("self", () => HealthCheckResult.Healthy(), ["live", SharedReadiness.Tag])
    .AddDbContextCheck<FileSentryDbContext>("postgresql", tags: [SharedReadiness.Tag])
    .AddCheck<ClamAvHealthCheck>("clamav", tags: [SharedReadiness.Tag])
    .AddCheck<ClamAvSelfTestHealthCheck>("clamav-self-test", tags: [SharedReadiness.Tag]);

var app = builder.Build();
var trustedProxies = new TrustedProxyOptions(app.Configuration);

_ = app.Services.GetRequiredService<IOptions<PostgreSqlOptions>>().Value;
_ = app.Services.GetRequiredService<IOptions<ClamAvOptions>>().Value;
_ = app.Services.GetRequiredService<IOptions<JwtOptions>>().Value;
_ = app.Services.GetRequiredService<IOptions<ServiceAuthenticationOptions>>().Value;
_ = app.Services.GetRequiredService<IOptions<AuthenticationRateLimitOptions>>().Value;
_ = app.Services.GetRequiredService<IOptions<UploadRateLimitOptions>>().Value;
_ = app.Services.GetRequiredService<IOptions<UploadLimitOptions>>().Value;
_ = app.Services.GetRequiredService<IOptions<StorageOptions>>().Value;
_ = app.Services.GetRequiredService<IOptions<StorageQuotaOptions>>().Value;
_ = app.Services.GetRequiredService<IOptions<StorageCapacityOptions>>().Value;
_ = app.Services.GetRequiredService<IOptions<ScanBacklogOptions>>().Value;
_ = app.Services.GetRequiredService<IOptions<StorageMaintenanceOptions>>().Value;
_ = app.Services.GetRequiredService<IOptions<ScannerWorkerOptions>>().Value;
_ = app.Services.GetRequiredService<IOptions<TelemetryOptions>>().Value;
_ = app.Services.GetRequiredService<StoragePathProvider>();
// FileScanWorkflowService would work without it, but not check ClamAV before a file becomes Clean.
_ = app.Services.GetRequiredService<ClamAvSelfTest>();

if (args.Contains(DatabaseMigrationRunner.CommandArgument, StringComparer.Ordinal))
{
    await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
    var migrationRunner = scope.ServiceProvider.GetRequiredService<DatabaseMigrationRunner>();
    await migrationRunner.RunAsync(CancellationToken.None);
    return;
}

int acceptArgument = Array.IndexOf(args, StorageAcceptCommand.CommandArgument);
if (acceptArgument >= 0)
{
    await using AsyncServiceScope scope = app.Services.CreateAsyncScope();
    Environment.ExitCode = await scope.ServiceProvider.GetRequiredService<StorageAcceptCommand>()
        .RunAsync(args.ElementAtOrDefault(acceptArgument + 1), Console.Out, CancellationToken.None);
    return;
}

if (args.Contains(DocumentCheckCommand.CommandArgument, StringComparer.Ordinal))
{
    Environment.ExitCode = await app.Services.GetRequiredService<DocumentCheckCommand>()
        .RunAsync(Console.Out, CancellationToken.None);
    return;
}

// Before anything is written to storage, including the test file of the next check.
await using (AsyncServiceScope scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<StorageIdentityStartup>().RunAsync(CancellationToken.None);
}

app.Services.GetRequiredService<ScanSpaceGuard>().CheckAtStartup();
StorageLayoutCheck.Run(app.Services.GetRequiredService<StoragePathProvider>(), app.Logger);
app.Services.GetRequiredService<StorageCapacityGuard>().WarnIfSpaceIsInsufficientAtStartup();
if (exportsMetrics)
{
    // Nothing else needs them before the first scan, so they are created here.
    _ = app.Services.GetRequiredService<SampledMetrics>();
    _ = app.Services.GetRequiredService<ScanMetrics>();
    _ = app.Services.GetRequiredService<ClamAvSelfTestMetrics>();
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseMiddleware<CorrelationIdMiddleware>();
app.Use((context, next) =>
{
    if (trustedProxies.IsTrusted(context.Connection.RemoteIpAddress))
    {
        // Read exactly one hop. A missing or malformed final value must never expose an earlier one.
        IHeaderDictionary headers = context.Request.Headers;
        if (TrustedProxyOptions.ParseAddress(LastValue(headers["X-Forwarded-For"])) is { } client)
        {
            context.Connection.RemoteIpAddress = client;
        }

        string scheme = LastValue(headers["X-Forwarded-Proto"]);
        if (string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase)
            || string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase))
        {
            context.Request.Scheme = scheme;
        }
    }

    return next(context);

    static string LastValue(Microsoft.Extensions.Primitives.StringValues values)
    {
        string last = values.LastOrDefault() ?? string.Empty;
        return last[(last.LastIndexOf(',') + 1)..].Trim();
    }
});
app.UseHttpsRedirection();

app.UseRouting();
app.UseMiddleware<DatabaseUnavailableMiddleware>();
app.UseAuthentication();
app.UseAuthorization();
if (exportsMetrics)
{
    app.UseMiddleware<UploadMetricsMiddleware>();
}

app.UseRateLimiter();

app.MapControllers();
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = registration => registration.Tags.Contains("live")
}).AllowAnonymous();
// Like MapHealthChecks, but with the shared result.
app.Map(
        "/health/ready",
        ((IEndpointRouteBuilder)app).CreateApplicationBuilder()
            .UseMiddleware<HealthCheckMiddleware>(
                Options.Create(new HealthCheckOptions()),
                app.Services.GetRequiredService<SharedReadiness>())
            .Build())
    .WithDisplayName("Health checks")
    .AllowAnonymous();

app.Run();

public partial class Program;
