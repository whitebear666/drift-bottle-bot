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

var builder = Host.CreateApplicationBuilder(args);

builder.Configuration.AddUserSecrets<Worker>(optional: true);

var databasePath = builder.Configuration["Database:Path"] ?? "data/drift-bottle.db";
var databaseFullPath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, databasePath));
Directory.CreateDirectory(Path.GetDirectoryName(databaseFullPath)!);
var sqliteStore = new SqliteStore($"Data Source={databaseFullPath}");
await sqliteStore.InitializeAsync();

// Application
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.Configure<BottleOptions>(builder.Configuration.GetSection("Bottles"));
builder.Services.AddSingleton(sp => new BottleService(
    sp.GetRequiredService<IClock>(),
    sp.GetRequiredService<IBottleRepository>(),
    sp.GetRequiredService<IPickupRepository>(),
    sp.GetRequiredService<IUserStateRepository>(),
    sp.GetRequiredService<IUserBlockRepository>(),
    sp.GetRequiredService<IBanRepository>(),
    sp.GetRequiredService<IOptions<BottleOptions>>().Value));
builder.Services.AddSingleton<ConversationService>();
builder.Services.AddSingleton<ModerationService>();

builder.Services.AddSingleton(sqliteStore);
builder.Services.AddSingleton<IAdminRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IProductAnalyticsRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IBottleActivityRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<AdminService>();
builder.Services.AddSingleton<IReportRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IUserBlockRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IBanRepository>(sp => sp.GetRequiredService<SqliteStore>());

// Infrastructure (InMemory)
builder.Services.AddSingleton<IBottleRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IPickupRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IUserStateRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IUserRateLimitRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IConversationThreadRepository>(sp => sp.GetRequiredService<SqliteStore>());
builder.Services.AddSingleton<IConversationMessageRepository>(sp => sp.GetRequiredService<SqliteStore>());

// Bot hosted worker
builder.Services.AddHostedService<Worker>();
builder.Services.AddHostedService<NotificationDispatcher>();

// message commands
builder.Services.AddSingleton<ITelegramCommand, StartCommand>();
builder.Services.AddSingleton<ITelegramCommand, HelpCommand>();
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
host.Run();
