using Api;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using Application.Common;

namespace Test;

public sealed class BlindPhotoPreviewTests
{
    [Theory]
    [InlineData("withdraw")]
    [InlineData("reject")]
    [InlineData("none")]
    public async Task Preview_rechecks_review_eligibility_after_download(string action)
    {
        var directory = Directory.CreateTempSubdirectory("drift-blind-preview-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow;
            await store.InviteAsync(900, 101, now, ct);
            await store.InviteAsync(900, 102, now, ct);
            await store.AcceptInviteAsync(101, "blind-own-photo-consent-v2", now, ct);
            var id = (await store.AcceptInviteAsync(102, "blind-own-photo-consent-v2", now, ct))!.Value;
            byte[] jpeg = [0xff, 0xd8, 0xff, 0xd9];
            await store.SubmitPhotoAsync(id, 101, "safe-a", Convert.ToHexString(SHA256.HashData(jpeg)), now, ct);
            var audited = false;
            var result = await BlindPhotoPreview.ReadAsync(store, id, 101, 900, async (file, token) =>
            {
                Assert.Equal("safe-a", file);
                if (action == "withdraw") Assert.True(await store.WithdrawAsync(101, id, now, token));
                if (action == "reject") Assert.True(await store.ReviewPhotoAsync(900, id, 101, false, now, token));
                return jpeg;
            }, _ => { audited = true; return Task.CompletedTask; }, ct);
            Assert.Equal(action == "none", audited);
            Assert.Equal(action != "none", result is null);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Integrity_rejects_changed_bytes_invalid_format_and_invalid_hash()
    {
        byte[] jpeg = [0xff, 0xd8, 0xff, 0xd9];
        var hash = Convert.ToHexString(SHA256.HashData(jpeg));
        Assert.True(JpegIntegrity.Matches(jpeg, hash));
        Assert.False(JpegIntegrity.Matches([0xff, 0xd8, 0x00, 0xd9], hash));
        Assert.False(JpegIntegrity.Matches(jpeg, new string('z', 64)));
        Assert.False(JpegIntegrity.Matches([1, 2, 3, 4], hash));
    }
}
