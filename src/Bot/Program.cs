using Application.Bottles;
using Application.Bottles.Contracts;
using Application.Common;
using Application.Users.Contracts;
using Bot;
using Bot.Commands;
using Infrastructure.Bottles;
using Infrastructure.Users;
using Microsoft.Extensions.Configuration;
using Application.Conversations.Contracts;
using Infrastructure.Conversations;
using Application.Conversations;
using Application.Risk;
using Application.Risk.Contracts;
using Infrastructure.Risk;
using Bot.Moderation;
using Microsoft.Extensions.Options;
using Infrastructure.Sqlite;
using Application.Administration;
using Application.NightSea;
using Application.BlindExchange;

if (args.Length > 0 && args[0] == "authorize-update-skip")
{
    Environment.ExitCode = await BotUpdateRecoveryCommand.RunAsync(args);
    return;
}

var validateHost = args.Contains("--validate-host", StringComparer.Ordinal);
var builder = Host.CreateApplicationBuilder(args.Where(arg => arg != "--validate-host").ToArray());

if (builder.Environment.IsDevelopment())
    builder.Configuration.AddUserSecrets<Worker>(optional: true).AddEnvironmentVariables();

var blindOptions = builder.Configuration.GetSection("BlindExchange").Get<BlindExchangeOptions>() ?? new();
var moderatorIds = builder.Configuration.GetSection("Moderation:AdminUserIds").Get<long[]>() ?? [];
if (!builder.Environment.IsDevelopment()) ProductionModerationPolicy.Validate(moderatorIds);
blindOptions.ValidateReviewReadiness(moderatorIds);
blindOptions.ValidateProductionDelivery(builder.Environment.IsDevelopment());
blindOptions.ValidateWebReviewer(moderatorIds);

if (string.IsNullOrWhiteSpace(builder.Configuration["Telegram:BotToken"]))
    throw new InvalidOperationException("Missing Telegram:BotToken in configuration (User Secrets for development).");

var databasePath = builder.Configuration["Database:Path"] ?? "data/drift-bottle.db";
if (!builder.Environment.IsDevelopment() && !Path.IsPathFullyQualified(databasePath))
    throw new InvalidOperationException("Production requires an absolute Database:Path shared with the API service.");
if (!builder.Environment.IsDevelopment())
    StorageIsolationPolicy.ValidateDatabasePath(databasePath);
var databaseFullPath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, databasePath));
Directory.CreateDirectory(Path.GetDirectoryName(databaseFullPath)!);
var sqliteStore = SqliteStore.FromDatabasePath(databaseFullPath, new SystemClock());
await sqliteStore.InitializeAsync();
if (!validateHost && !blindOptions.Enabled)
    await sqliteStore.CloseDisabledExchangesAsync(DateTimeOffset.UtcNow, CancellationToken.None);

// Application
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddSingleton<INightSeaRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<NightSeaService>();
builder.Services.AddSingleton<Application.Stories.IStoryRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<Application.Stories.StoryService>();
builder.Services.Configure<BlindExchangeOptions>(builder.Configuration.GetSection("BlindExchange"));
builder.Services.AddSingleton<BlindExchangeService>(sp => new BlindExchangeService(
    sp.GetRequiredService<IBlindExchangeRepository>(), sp.GetRequiredService<IClock>(), sp.GetRequiredService<IOptions<BlindExchangeOptions>>().Value,
    builder.Configuration.GetSection("Moderation:AdminUserIds").Get<long[]>() ?? []));
builder.Services.Configure<BottleOptions>(builder.Configuration.GetSection("Bottles"));
builder.Services.AddSingleton(sp => new BottleService(
    sp.GetRequiredService<IClock>(),
    sp.GetRequiredService<IBottleRepository>(),
    sp.GetRequiredService<IPickupRepository>(),
    sp.GetRequiredService<IUserStateRepository>(),
    sp.GetRequiredService<IUserBlockRepository>(),
    sp.GetRequiredService<IBanRepository>(),
    sp.GetRequiredService<IOptions<BottleOptions>>().Value,
    sp.GetRequiredService<NightSeaService>()));
builder.Services.AddSingleton<ConversationService>();
builder.Services.AddSingleton<ModerationService>();

builder.Services.AddSingleton(sqliteStore);
builder.Services.AddSingleton<IBotUpdateRecoveryRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IDatabaseHealthRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IAdminRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IProductAnalyticsRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IBottleActivityRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IEngagementRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IReferralRegistration>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IIdentityUnlockRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IRegionalPoolRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IDailySeedRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IFeedbackNotificationRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<AdminService>();
builder.Services.AddSingleton<IReportRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IAdminReportAlertRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IConversationRiskAlertRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IUserBlockRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IBanRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IBlindExchangeRepository>(sp => sp.GetRequiredService<SqliteStore>());

// Infrastructure (InMemory)
builder.Services.AddSingleton<IBottleRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IPickupRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IUserStateRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IUserRateLimitRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IConversationThreadRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IConversationMessageRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IConversationDeliveryRepository>(sp => sp.GetRequiredService<SqliteStore>());

// Bot hosted worker
builder.Services.AddSingleton<BotRuntimeStatus>();
builder.Services.AddHostedService<Worker>();
builder.Services.AddHostedService<BotHealthEndpoint>();
builder.Services.AddHostedService<NotificationDispatcher>();

// message commands
builder.Services.AddSingleton<ITelegramCommand, StartCommand>();
builder.Services.AddSingleton<ITelegramCommand, HelpCommand>();
builder.Services.AddSingleton<ITelegramCommand, InviteCommand>();
builder.Services.AddSingleton<ITelegramCommand, EngagementCommand>();
builder.Services.AddSingleton<ITelegramCommand, MenuCommand>();
builder.Services.AddSingleton<ITelegramCommand, ComposeTextCommand>();
builder.Services.AddSingleton<ITelegramCommand, PhotoCommand>();
builder.Services.AddSingleton<ITelegramCommand, AdminCommand>();//����Ա��ƿ������

// callback commands
builder.Services.AddSingleton<ITelegramCallbackCommand, CallbackCommand>();
builder.Services.AddSingleton<ITelegramCallbackCommand, AdminCallbackCommand>();

//AdminCommand 
builder.Services.Configure<AdminOptions>(builder.Configuration.GetSection("Moderation"));

var host = builder.Build();
if (validateHost)
{
    // Construct hosted services without starting Telegram polling or sending messages.
    _ = host.Services.GetServices<IHostedService>().ToArray();
    Console.WriteLine("Bot host configuration and dependencies validated; polling was not started.");
    if (host is IAsyncDisposable asyncHost) await asyncHost.DisposeAsync();
    else host.Dispose();
    return;
}
host.Run();
