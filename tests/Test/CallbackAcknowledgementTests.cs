using System.Net;
using System.Text;
using System.Text.Json;
using Bot.Telegram;
using Telegram.Bot;
using Telegram.Bot.Exceptions;

namespace Test;

public sealed class CallbackAcknowledgementTests
{
    [Theory]
    [InlineData("Bad Request: query is too old and response timeout expired or query ID is invalid")]
    [InlineData("Bad Request: query ID is invalid")]
    public async Task Expired_callback_does_not_interrupt_the_action(string description)
    {
        using var http = new HttpClient(new ErrorHandler(400, description));
        var bot = new TelegramBotClient("123456:local_test_token", http);
        await CallbackAcknowledgement.TryAnswerAsync(bot, "expired");
    }

    [Theory]
    [InlineData(400, "Bad Request: other error")]
    [InlineData(429, "Too Many Requests")]
    public async Task Other_errors_are_not_suppressed(int code, string description)
    {
        using var http = new HttpClient(new ErrorHandler(code, description));
        var bot = new TelegramBotClient("123456:local_test_token", http);
        await Assert.ThrowsAsync<ApiRequestException>(() => CallbackAcknowledgement.TryAnswerAsync(bot, "id"));
    }

    private sealed class ErrorHandler(int code, string description) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonSerializer.Serialize(new { ok = false, error_code = code, description });
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)code)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
