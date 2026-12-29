using Application.BlindExchange;
using Application.Common;
using System.Security.Cryptography;

namespace Api;

internal static class BlindParticipantPortal
{

    public static void Map(WebApplication app, BlindExchangeOptions options, long[] moderators, string? botToken,
        Func<string, CancellationToken, Task<byte[]>>? download = null, TimeProvider? timeProvider = null)
    {
        if (!options.Enabled || string.IsNullOrWhiteSpace(options.ParticipantPortalUrl)) return;
        if (string.IsNullOrWhiteSpace(botToken)) throw new InvalidOperationException("Participant portal requires a Telegram bot token.");
        var clock = timeProvider ?? TimeProvider.System;
        var verifier = new TelegramInitDataVerifier(botToken, clock);
        app.MapGet("/exchange", (HttpContext context) =>
        {
            SecureHeaders(context);
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            context.Response.Headers["Content-Security-Policy"] = $"default-src 'none'; script-src https://telegram.org 'nonce-{nonce}'; style-src 'unsafe-inline'; connect-src 'self'; img-src 'self' blob:; base-uri 'none'; form-action 'none'; frame-ancestors https://web.telegram.org";
            return Results.Content("""
                <!doctype html><html lang="zh"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
                <title>盲盒查看</title><script src="https://telegram.org/js/telegram-web-app.js"></script></head>
                <body><h1>盲盒查看</h1><p id="status">照片短时展示，再次查看需重新验证权限。</p><button id="load">查看对方照片</button><img id="photo" alt="交换照片" style="max-width:100%;display:none">
                <script nonce="__SCRIPT_NONCE__">
                const web = window.Telegram?.WebApp; web?.ready();
                const statusEl = document.getElementById('status'), image = document.getElementById('photo');
                let pending = null, generation = 0, hideTimer = null;
                function clearPhoto() {
                  generation++; pending?.abort(); pending = null;
                  if (hideTimer !== null) { clearTimeout(hideTimer); hideTimer = null; }
                  image.style.display = 'none';
                  if (image.src.startsWith('blob:')) URL.revokeObjectURL(image.src);
                  image.removeAttribute('src');
                  statusEl.textContent = '照片短时展示，再次查看需重新验证权限。';
                }
                document.addEventListener('visibilitychange', () => { if (document.hidden) clearPhoto(); });
                window.addEventListener('blur', clearPhoto);
                window.addEventListener('pagehide', clearPhoto);
                document.getElementById('load').onclick = async () => {
                  clearPhoto();
                  const id = new URLSearchParams(location.search).get('exchangeId');
                  if (!web?.initData || !id) { statusEl.textContent = '请从 Telegram 中打开入口。'; return; }
                  const controller = new AbortController(), current = generation; pending = controller;
                  try {
                    const response = await fetch('/exchange/photo/' + encodeURIComponent(id), {
                      method:'POST', headers:{'X-Telegram-Init-Data':web.initData}, cache:'no-store', credentials:'omit', signal:controller.signal
                    });
                    if (!response.ok) throw new Error();
                    const blob = await response.blob();
                    if (current !== generation || document.hidden) return;
                    image.src = URL.createObjectURL(blob); image.style.display='block'; statusEl.textContent='';
                    hideTimer = setTimeout(() => { clearPhoto(); statusEl.textContent='展示已结束，请重新验证后查看。'; }, 30000);
                  } catch {
                    if (current === generation) { clearPhoto(); statusEl.textContent='无法查看：交换未授权、已撤回或已过期。'; }
                  } finally { if (pending === controller) pending = null; }
                };
                </script></body></html>
                """.Replace("__SCRIPT_NONCE__", nonce, StringComparison.Ordinal), "text/html; charset=utf-8");
        }).RequireRateLimiting("blind-portal");
        app.MapPost("/exchange/photo/{id:guid}", async (Guid id, HttpContext context, IBlindExchangeRepository store,
            IUserRateLimitRepository limits, CancellationToken ct) =>
        {
            SecureHeaders(context);
            var headers = context.Request.Headers["X-Telegram-Init-Data"];
            var viewer = headers.Count == 1 ? verifier.Verify(headers[0]) : null;
            if (viewer is null || moderators.Contains(viewer.Value)) return Results.Unauthorized();
            if (!await limits.TryAcquireAsync(viewer.Value, "blind-portal-photo", clock.GetUtcNow(), 10, TimeSpan.FromMinutes(1), ct))
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            try
            {
                var bytes = await BlindParticipantPhoto.ReadAsync(store, id, viewer.Value, moderators,
                    download ?? ((fileId, token) => TelegramPhotoDownloader.DownloadAsync(botToken, fileId, token)),
                    () => clock.GetUtcNow(), ct, () => verifier.Verify(headers[0]) == viewer);
                if (verifier.Verify(headers[0]) != viewer) return Results.Unauthorized();
                return bytes is null ? Results.NotFound() : Results.File(bytes, "image/jpeg");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (PhotoDownloadBusyException) { return Results.StatusCode(503); }
            catch (ImageTooLargeException) { return Results.StatusCode(413); }
            catch (TimeoutException) { return Results.StatusCode(504); }
            catch (Exception) { return Results.StatusCode(502); }
        }).RequireRateLimiting("blind-portal");
    }

    private static void SecureHeaders(HttpContext context)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    }
}
