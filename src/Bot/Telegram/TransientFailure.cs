namespace Bot.Telegram;

internal static class TransientFailure
{
    public static bool Is(Exception ex) => ex is HttpRequestException or TimeoutException or OperationCanceledException
        || ex is global::Telegram.Bot.Exceptions.ApiRequestException api && (api.ErrorCode == 429 || api.ErrorCode >= 500)
        || ex is Microsoft.Data.Sqlite.SqliteException sqlite && sqlite.SqliteErrorCode is 5 or 6
        || ex is global::Telegram.Bot.Exceptions.RequestException { InnerException: { } inner } && Is(inner);
}
