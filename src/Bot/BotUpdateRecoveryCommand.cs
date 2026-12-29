using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Bot;

internal static class BotUpdateRecoveryCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 4 || Console.IsInputRedirected || Console.IsOutputRedirected ||
            !Path.IsPathFullyQualified(args[1]) || !File.Exists(args[1]) ||
            !long.TryParse(args[2], out var botId) || botId <= 0 || !int.TryParse(args[3], out var updateId) || updateId <= 0)
        {
            Console.Error.WriteLine("Usage (interactive): dotnet Bot.dll authorize-update-skip ABSOLUTE_DATABASE_PATH BOT_ID UPDATE_ID");
            return 2;
        }
        Console.WriteLine($"Database: {Path.GetFullPath(args[1])}; bot: {botId}; update: {updateId}");
        Console.WriteLine("This permanently discards this update for the bot. Inspect the failure and back up first.");
        Console.Write("Type SKIP to authorize: ");
        if (Console.ReadLine() != "SKIP") return 2;
        try
        {
            var connection = new SqliteConnectionStringBuilder { DataSource = args[1], Mode = SqliteOpenMode.ReadWrite, Pooling = false };
            var store = new SqliteStore(connection.ToString());
            if (!await store.AuthorizeSkipAsync(botId, updateId, Environment.UserName, CancellationToken.None)) return 1;
            Console.WriteLine("Skip authorized for one hour. The running bot will apply it when it encounters this update.");
            return 0;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or ArgumentException)
        {
            Console.Error.WriteLine("Authorization failed (" + ex.GetType().Name + ").");
            return 1;
        }
    }
}
