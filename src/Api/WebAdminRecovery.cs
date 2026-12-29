using Application.Administration;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;

namespace Api;

public static class WebAdminRecovery
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 3 || Console.IsInputRedirected || Console.IsOutputRedirected ||
            !Path.IsPathFullyQualified(args[1]) || !File.Exists(args[1]) || !WebAdminPasswords.ValidUsername(args[2]))
        {
            Console.Error.WriteLine("Usage (interactive terminal): dotnet Api.dll recover-web-admin ABSOLUTE_DATABASE_PATH USERNAME");
            return 2;
        }
        try
        {
            Console.WriteLine($"Database: {Path.GetFullPath(args[1])}; account: {args[2]}");
            Console.Write("Type RECOVER to reset and enable this existing account: ");
            if (Console.ReadLine() != "RECOVER") return 2;
            var password = ReadPassword("New password (16-256 characters): ");
            var confirmation = ReadPassword("Confirm password: ");
            if (password != confirmation) { Console.Error.WriteLine("Passwords do not match."); return 2; }
            var hash = WebAdminPasswords.Hash(password);
            var connection = new SqliteConnectionStringBuilder { DataSource = args[1], Mode = SqliteOpenMode.ReadWrite, Pooling = false };
            var store = new SqliteStore(connection.ToString());
            if (!await store.RecoverWebAdminAsync(args[2], hash, Environment.UserName, CancellationToken.None))
            {
                Console.Error.WriteLine("Account not found; no changes made.");
                return 1;
            }
            Console.WriteLine("Account recovered; previous sessions revoked. Audit recorded.");
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or SqliteException or IOException or InvalidOperationException)
        {
            Console.Error.WriteLine("Recovery failed (" + ex.GetType().Name + ").");
            return 1;
        }
    }

    private static string ReadPassword(string prompt)
    {
        Console.Write(prompt);
        var chars = new List<char>();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace) { if (chars.Count > 0) chars.RemoveAt(chars.Count - 1); }
            else if (!char.IsControl(key.KeyChar) && chars.Count < 257) chars.Add(key.KeyChar);
        }
        Console.WriteLine();
        return new string(chars.ToArray());
    }
}
