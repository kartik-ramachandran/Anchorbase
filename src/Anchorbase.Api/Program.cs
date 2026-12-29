using Anchorbase.Api.A2a;
using Anchorbase.Api.Data;
using Anchorbase.Api.Realtime;
using Anchorbase.Api.Storage;
using Anchorbase.Api.Webhooks;
using Anchorbase.Api.Endpoints;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Mcp;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;

var builder = WebApplication.CreateBuilder(args);
builder.AddAnchorbaseTelemetry(); // OpenTelemetry, when OTEL_EXPORTER_OTLP_ENDPOINT is set.

// Outbound calls to addresses people supply: checked again as each connection is made, and never redirected.
static HttpMessageHandler Guarded(IServiceProvider sp) =>
    Anchorbase.Api.A2a.NetworkGuard.Handler(sp.GetRequiredService<IOptions<AnchorOptions>>().Value);

builder.Services.Configure<AnchorOptions>(builder.Configuration.GetSection("Anchorbase"));
Anchorbase.Api.Security.WebHardening.AddProxy(builder.Services, builder.Configuration.GetSection("Anchorbase:Proxy").Get<ProxyOptions>() ?? new());

// Each project's data lives in a database of its own (or, for older projects, the region's own). A request about a
// project (ProjectScope, set right after routing) gets that project's database; anything else gets the region's.
// Read lazily, so test hosts and environment variables can supply the connection string.
builder.Services.AddSingleton<ProjectDatabases>();
builder.Services.AddScoped<ProjectScope>();
builder.Services.AddDbContext<AnchorDb>((sp, o) =>
{
    var cs = sp.GetRequiredService<ProjectDatabases>().ConnectionFor(sp.GetRequiredService<ProjectScope>().ProjectId);
    if (AnchorDb.IsPostgres(cs)) o.UseNpgsql(cs);
    else o.UseSqlite(cs);
});

// The global control plane: people, organisations, the project directory, shared keys. Defaults to the regional
// database, which is right for a single region; point every region at one control database to run several.
builder.Services.AddDbContext<ControlDb>((sp, o) =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var cs = config.GetConnectionString("Control") ?? config.GetConnectionString("Anchorbase") ?? "Data Source=anchorbase.db";
    if (AnchorDb.IsPostgres(cs)) o.UseNpgsql(cs);
    else o.UseSqlite(cs);
});
builder.Services.AddScoped<Anchorbase.Api.Regions.ControlPlane>();

builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton(PackCatalog.LoadEmbedded());
builder.Services.AddScoped<ProjectWriter>();
builder.Services.AddSingleton<QuotaService>();
builder.Services.AddScoped<RecordService>();
builder.Services.AddScoped<IntegrityService>();
builder.Services.AddScoped<ProposalService>();
builder.Services.AddScoped<SyncService>();
builder.Services.AddScoped<AdminService>();
builder.Services.AddScoped<HandoffService>();
builder.Services.AddScoped<StorageService>();
// Resumable (tus) uploads, with a sweep for unfinished ones that expire, and images resized on download.
builder.Services.AddScoped<Anchorbase.Api.Storage.ResumableUploads>();
builder.Services.AddSingleton<Anchorbase.Api.Storage.ResumableSweeper>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Anchorbase.Api.Storage.ResumableSweeper>());
builder.Services.AddSingleton<Anchorbase.Api.Storage.ImageTransformer>();
// Files, raw import sources and lake exports: on disk, in Azure Blob storage, or in S3 (or an S3-compatible store),
// always in this deployment's region. Each region may use a different one.
builder.Services.AddSingleton<Anchorbase.Api.Storage.IBlobStore>(sp =>
{
    var opt = sp.GetRequiredService<IOptions<AnchorOptions>>();
    return opt.Value.Blobs.Provider.ToLowerInvariant() switch
    {
        "azure" => new Anchorbase.Api.Storage.AzureBlobStore(opt),
        "s3" => new Anchorbase.Api.Storage.S3BlobStore(opt),
        "disk" => new Anchorbase.Api.Storage.DiskBlobStore(opt),
        var other => throw new InvalidOperationException($"Anchorbase:Blobs:Provider is disk, azure or s3, not '{other}'."),
    };
});
builder.Services.AddScoped<WebhookService>();
builder.Services.AddScoped<Anchorbase.Api.Import.ImportService>();
builder.Services.AddScoped<QueryService>();
builder.Services.AddScoped<Anchorbase.Api.Silver.SilverService>();
builder.Services.AddScoped<Anchorbase.Api.Gold.GoldService>();
builder.Services.AddScoped<SchemaService>();
builder.Services.AddScoped<SchemaProposals>();
builder.Services.AddScoped<Anchorbase.Api.Silver.AgentSql>();
builder.Services.AddScoped<TableRecovery>();
builder.Services.AddScoped<SqlEditor>();
builder.Services.AddScoped<Anchorbase.Api.Auth.AppAuthService>();
Anchorbase.Api.Auth.SmsServices.AddSms(builder.Services); // Text messages for phone sign-in: the outbox, or Twilio.
builder.Services.AddHttpClient(Anchorbase.Api.Auth.AppAuthService.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(20)).ConfigurePrimaryHttpMessageHandler(Guarded);
builder.Services.AddScoped<Anchorbase.Api.Functions.FunctionService>();
// Jobs: functions run later, at a time, or on their schedule, with retries and a limit on how many run at once.
builder.Services.AddScoped<Anchorbase.Api.Functions.JobService>();
builder.Services.AddSingleton<Anchorbase.Api.Functions.JobRunner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Anchorbase.Api.Functions.JobRunner>());
builder.Services.AddSingleton<Anchorbase.Api.Functions.FunctionScheduler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Anchorbase.Api.Functions.FunctionScheduler>());
// Functions' fetch: no redirects followed (a redirect could lead to an address the network guard would refuse).
builder.Services.AddHttpClient(Anchorbase.Api.Functions.FunctionService.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30))
    .ConfigurePrimaryHttpMessageHandler(Guarded);
builder.Services.AddSingleton<DroppedTablePurger>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DroppedTablePurger>());
builder.Services.AddScoped<Anchorbase.Api.Vectors.VectorService>();
builder.Services.AddHttpClient(Anchorbase.Api.Vectors.OpenAiEmbedder.HttpClientName);
builder.Services.AddSingleton<Anchorbase.Api.Vectors.EmbeddingWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Anchorbase.Api.Vectors.EmbeddingWorker>());
builder.Services.AddScoped<Anchorbase.Api.Lake.LakeService>();
// Octa, the studio's assistant: Claude or any OpenAI-style model (Ollama, LM Studio, OpenAI, Azure OpenAI).
builder.Services.AddScoped<Anchorbase.Api.Assistant.AssistantToolbox>();
builder.Services.AddScoped<Anchorbase.Api.Assistant.AssistantService>();
builder.Services.AddSingleton<Anchorbase.Api.Assistant.ClaudeChatModel>();
builder.Services.AddSingleton<Anchorbase.Api.Assistant.OpenAiChatModel>();
builder.Services.AddHttpClient(Anchorbase.Api.Assistant.OpenAiChatModel.HttpClientName, (sp, c) =>
    c.Timeout = TimeSpan.FromSeconds(Math.Max(10, sp.GetRequiredService<IOptions<AnchorOptions>>().Value.Assistant.TimeoutSeconds)));
builder.Services.AddHostedService<Anchorbase.Api.Lake.LakeExporter>();
builder.Services.AddSingleton<Anchorbase.Api.Gold.GoldRefresher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Anchorbase.Api.Gold.GoldRefresher>());
builder.Services.AddScoped<Anchorbase.Api.Regions.RegionClient>();
builder.Services.AddScoped<Anchorbase.Api.Regions.RegionMover>();
builder.Services.AddSingleton<Anchorbase.Api.Regions.IncomingTransfers>();
builder.Services.AddScoped<Anchorbase.Api.Regions.OrgGold>();
builder.Services.AddHttpClient(Anchorbase.Api.Regions.RegionClient.HttpClientName);
builder.Services.AddScoped<Anchorbase.Api.Accounts.AccountService>();
builder.Services.AddScoped<Anchorbase.Api.Accounts.SsoService>();
builder.Services.AddScoped<Anchorbase.Api.Accounts.SamlService>();
builder.Services.AddSingleton<Anchorbase.Api.Accounts.DomainTxtLookup>();
builder.Services.AddSingleton<Anchorbase.Api.Accounts.EmailSender>();
builder.Services.AddHttpClient(Anchorbase.Api.Accounts.SsoService.HttpClientName).ConfigurePrimaryHttpMessageHandler(Guarded);

// Encrypts SSO client secrets, the SSO state cookie and silver passwords. The keys live in the control plane, so
// every server in every region can read what another wrote. Set Anchorbase:KeysFolder to keep them on disk instead.
var dataProtection = builder.Services.AddDataProtection().SetApplicationName("Anchorbase");
if (builder.Configuration["Anchorbase:KeysFolder"] is { Length: > 0 } keysFolder)
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysFolder));
else
    dataProtection.PersistKeysToDbContext<ControlDb>();
// In production, encrypt those keys at rest with a certificate (a .pfx every server in every region can read).
if (builder.Configuration["Anchorbase:KeysCertificatePath"] is { Length: > 0 } certPath)
    dataProtection.ProtectKeysWithCertificate(System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12FromFile(
        certPath, builder.Configuration["Anchorbase:KeysCertificatePassword"]));

// Slows down password guessing and email flooding: a fixed number of sign-in requests per minute per address.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Every key (or person, or address) gets its own budget across the whole API, so one runaway agent cannot starve the rest.
    o.GlobalLimiter = Anchorbase.Api.Security.WebHardening.PerKey();
    o.OnRejected = async (context, ct) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "60";
        Anchorbase.Api.Infrastructure.Telemetry.RateLimited.Add(1);
        await context.HttpContext.Response.WriteAsJsonAsync(new { error = "rate_limited", message = "Too many requests from this key. Try again in a minute." }, ct);
    };
    o.AddPolicy("auth", http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "local",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value.AuthRequestsPerMinute),
            Window = TimeSpan.FromMinutes(1),
        }));
    // Sign-in for a project's own app users: per address, as for the studio's sign-in.
    o.AddPolicy("app-auth", http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        "app:" + (http.Connection.RemoteIpAddress?.ToString() ?? "local"),
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value.AuthRequestsPerMinute),
            Window = TimeSpan.FromMinutes(1),
        }));
    // Octa: each message can run several model calls, so a person gets a steady few a minute.
    o.AddPolicy("assistant", http => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        http.Request.Headers.Authorization.ToString() is { Length: > 0 } auth ? auth
            : http.Request.Cookies[Anchorbase.Api.Accounts.AccountService.CookieName] ?? http.Connection.RemoteIpAddress?.ToString() ?? "local",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) }));
});
builder.Services.AddSingleton<Anchorbase.Api.Security.SecretBox>();
// Governance: approval policies, who may approve, notifications, the agents' kill switch; and what agents read.
builder.Services.AddScoped<GovernanceService>();
builder.Services.AddScoped<UndoService>();
builder.Services.AddScoped<ErasureService>();
builder.Services.AddSingleton<AnchorKeys>();
builder.Services.AddScoped<AnchorService>();
builder.Services.AddScoped<BranchService>();
builder.Services.AddSingleton<BackupStore>();
builder.Services.AddScoped<BackupService>();
builder.Services.AddScoped<PlatformService>();
builder.Services.AddAnchorbaseHealth();
builder.Services.AddHostedService<DatabaseMaintenance>();
builder.Services.AddSingleton<KeyMeter>();
builder.Services.AddSingleton<ReadLog>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ReadLog>());
builder.Services.AddSingleton<Notifier>();
builder.Services.AddHttpClient(Notifier.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15)).ConfigurePrimaryHttpMessageHandler(Guarded);
builder.Services.AddSingleton<GovernanceWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<GovernanceWorker>());
builder.Services.AddSingleton<AuditForwarder>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AuditForwarder>());
builder.Services.AddSingleton<ChangeNotifier>();
builder.Services.AddSingleton<WriteBatcher>();
// Streams: topics of messages, Kafka-style, kept in the project's database.
builder.Services.AddSingleton<Anchorbase.Api.Streams.StreamSignals>();
builder.Services.AddSingleton<Anchorbase.Api.Streams.StreamAppender>();
builder.Services.AddScoped<Anchorbase.Api.Streams.StreamService>();
builder.Services.AddScoped<Anchorbase.Api.Streams.ConsumerGroups>();
builder.Services.AddSingleton<Anchorbase.Api.Streams.StreamRetention>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Anchorbase.Api.Streams.StreamRetention>());
builder.Services.AddSingleton<Anchorbase.Api.Streams.TopicTriggers>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Anchorbase.Api.Streams.TopicTriggers>());
// The Kafka protocol (off unless Anchorbase:Streams:Kafka:Enabled), for Kafka clients and tools.
builder.Services.AddSingleton<Anchorbase.Api.Kafka.KafkaNodes>();
builder.Services.AddSingleton<Anchorbase.Api.Kafka.KafkaCoordinator>();
builder.Services.AddSingleton<Anchorbase.Api.Kafka.KafkaServer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Anchorbase.Api.Kafka.KafkaServer>());
builder.Services.AddMemoryCache();
// A machine-readable description of the API at /openapi/v1.json, for SDKs, clients and tools.
builder.Services.AddOpenApi();
builder.Services.AddSingleton<ClusterBus>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ClusterBus>());
builder.Services.AddSingleton<RealtimeHub>();
builder.Services.AddSingleton<Anchorbase.Api.Graph.GraphChangeFeed>();
builder.Services.AddSingleton<WebhookDispatcher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<WebhookDispatcher>());
builder.Services.AddHttpClient(HandoffService.HttpClientName).ConfigurePrimaryHttpMessageHandler(Guarded);
builder.Services.AddHttpClient(WebhookDispatcher.HttpClientName).ConfigurePrimaryHttpMessageHandler(Guarded);

builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull);

builder.Services.AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation { Name = "anchorbase", Title = "Anchorbase", Version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "dev" };
        options.ServerInstructions = AnchorMcp.Instructions;
    })
    .WithHttpTransport(http => http.Stateless = true)
    .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [.. AnchorMcp.Tools] }))
    .WithCallToolHandler(async (context, ct) =>
        await AnchorMcp.CallAsync(context.Params?.Name ?? "", context.Params?.Arguments, context.Services!, ct));

var app = builder.Build();

var region = app.Services.GetRequiredService<IOptions<AnchorOptions>>().Value.Region;
if (string.IsNullOrWhiteSpace(region))
    throw new InvalidOperationException("Set Anchorbase:Region. Every deployment serves exactly one region.");

using (var scope = app.Services.CreateScope())
{
    var regional = scope.ServiceProvider.GetRequiredService<AnchorDb>();
    var control = scope.ServiceProvider.GetRequiredService<ControlDb>();
    SchemaUpgrader.Upgrade(regional, "regional", SchemaUpgrader.Regional);
    SchemaUpgrader.Upgrade(control, "control", SchemaUpgrader.Control);
    RegionGuard.Check(regional, region, "The region's database"); // A server pointed at another region's database stops here.
    var vectorLog = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Anchorbase.Vectors");
    Anchorbase.Api.Vectors.VectorService.PgVectorReady = await Anchorbase.Api.Silver.SilverService.EnsurePgVectorAsync(regional, vectorLog);

    // The home database now; every project's own database in the background (DatabaseMaintenance), and each is
    // upgraded the first time it is used anyway, so a region with many projects starts serving at once.
    var databases = scope.ServiceProvider.GetRequiredService<ProjectDatabases>();
    await DatabaseMaintenance.MaintainAsync(databases.Home, databases.Home, control, region, scope.ServiceProvider.GetRequiredService<Anchorbase.Api.Security.SecretBox>(), vectorLog, CancellationToken.None);
}

// Behind a proxy that does TLS: the real client address and scheme, from the proxies the settings name only.
if (app.Services.GetRequiredService<IOptions<AnchorOptions>>().Value.Proxy.Enabled) app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment()) app.UseHsts();
app.Use(Anchorbase.Api.Security.WebHardening.HeadersAsync);

// ApiError thrown anywhere becomes a JSON error with its status.
app.Use(async (http, next) =>
{
    try
    {
        await next(http);
    }
    catch (ApiError e) when (!http.Response.HasStarted)
    {
        await ErrorResponse.WriteAsync(http, e);
    }
    catch (BadHttpRequestException e) when (!http.Response.HasStarted)
    {
        http.Response.StatusCode = StatusCodes.Status400BadRequest;
        await http.Response.WriteAsJsonAsync(new { error = "bad_request", message = e.Message });
    }
});

// The console: static files in wwwroot, signed in with an owner key held in the browser tab.
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // Revalidate on every load, so an updated console is never served stale from the browser cache.
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
});

// Which project this request is about, before anything opens its database: from the route, or for the endpoints a key
// alone names (MCP, GraphQL at /graphql/v1), from the key directory.
app.Use(async (http, next) =>
{
    var scope = http.RequestServices.GetRequiredService<ProjectScope>();
    if (http.GetRouteValue("projectId") is string projectId) scope.ProjectId = projectId;
    else if (KeyAuthMiddleware.ReadToken(http.Request) is { } oauth && Anchorbase.Api.Mcp.McpOAuth.ReadAccess(http, oauth) is { } granted)
    {
        scope.ProjectId = granted.ProjectId; // An OAuth access token names its project itself.
    }
    else if (KeyAuthMiddleware.ReadToken(http.Request) is { } appToken && appToken.StartsWith("eyJ", StringComparison.Ordinal))
    {
        scope.ProjectId = Anchorbase.Api.Auth.AppAuthService.ProjectOfToken(appToken); // An app user's token names its project; it is checked later.
    }
    else if (KeyAuthMiddleware.ReadToken(http.Request) is { } token)
    {
        var hash = Keys.Hash(token);
        scope.ProjectId = await http.RequestServices.GetRequiredService<ControlDb>().KeyDirectory.AsNoTracking()
            .Where(k => k.KeyHash == hash).Select(k => k.ProjectId).FirstOrDefaultAsync(http.RequestAborted);
    }

    await next(http);
});

// Browser apps on the websites a project allows (CORS), answered before keys are checked: preflights carry none.
app.Use(Anchorbase.Api.Security.Cors.MiddlewareAsync);
app.UseMiddleware<KeyAuthMiddleware>();
app.UseRateLimiter();
app.UseWebSockets(); // GraphQL subscriptions.
// Writes sent with an Idempotency-Key happen once; a retry gets the first answer.
app.Use(Anchorbase.Api.Infrastructure.Idempotency.MiddlewareAsync);
app.MapAnchorbaseApi();
app.MapGovernance();
app.MapAnchorbaseHealth();
app.MapMcpOAuth();
app.MapBranches();
app.MapBackups();
app.MapCapacity();
app.MapPlatformAdmin();
app.MapSearch();
app.MapPlatformApi();
app.MapLayers();
app.MapSchema();
app.MapSql();
app.MapFunctions();
if (app.Services.GetRequiredService<IOptions<AnchorOptions>>().Value.Streams.Enabled) app.MapStreams();
app.MapAppAuth();
app.MapAssistant();
Anchorbase.Api.Regions.RegionApi.MapRegions(app);
Anchorbase.Api.Accounts.AccountApi.MapAccounts(app);
Anchorbase.Api.Graph.GraphApi.MapGraphQL(app);
app.MapA2a();
app.MapMcp("/mcp");
app.MapOpenApi();

app.Run();

public partial class Program;
