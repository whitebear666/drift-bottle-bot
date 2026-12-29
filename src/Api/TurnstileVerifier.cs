using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Api;

public sealed record TurnstileSettings(bool Enabled, string SiteKey, string SecretKey, string Hostname)
{
    public void ValidateProductionDecision(bool networkOnlyApproved)
    {
        Validate();
        if (!Enabled && !networkOnlyApproved)
            throw new InvalidOperationException("Production requires Turnstile or explicit AdminWeb:NetworkOnlyApproved with restricted admin IPs.");
    }

    public void Validate()
    {
        if (Enabled && (string.IsNullOrWhiteSpace(SiteKey) || string.IsNullOrWhiteSpace(SecretKey) ||
            string.IsNullOrWhiteSpace(Hostname) || Uri.CheckHostName(Hostname) == UriHostNameType.Unknown))
            throw new InvalidOperationException("Enabled Turnstile requires site key, secret key and a valid hostname.");
    }
}

public sealed class TurnstileVerifier(HttpClient client, TurnstileSettings settings)
{
    public async Task<bool> VerifyAsync(string token, CancellationToken ct)
    {
        if (!settings.Enabled) return true;
        if (string.IsNullOrWhiteSpace(token) || token.Length > 2048) return false;
        try
        {
            using var body = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["secret"] = settings.SecretKey,
                ["response"] = token
            });
            using var response = await client.PostAsync("https://challenges.cloudflare.com/turnstile/v0/siteverify", body, ct);
            if (!response.IsSuccessStatusCode) return false;
            var result = await response.Content.ReadFromJsonAsync<VerificationResult>(ct);
            return result is { Success: true } &&
                string.Equals(result.Hostname, settings.Hostname, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(result.Action, "admin_login", StringComparison.Ordinal);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or NotSupportedException)
        {
            return false;
        }
    }

    private sealed record VerificationResult(
        [property: JsonPropertyName("success")] bool Success,
        [property: JsonPropertyName("hostname")] string? Hostname,
        [property: JsonPropertyName("action")] string? Action);
}
