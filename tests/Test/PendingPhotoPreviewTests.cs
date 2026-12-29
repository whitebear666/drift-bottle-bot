using Api;
using Application.Bottles.Contracts;
using Domain.Bottles;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;

namespace Test;

public sealed class PendingPhotoPreviewTests
{
    [Theory]
    [InlineData("jpeg", "image/jpeg")]
    [InlineData("png", "image/png")]
    [InlineData("webp", "image/webp")]
    [InlineData("gif", "image/gif")]
    public async Task Preview_accepts_supported_original_formats_with_matching_hash(string format, string mediaType)
    {
        byte[] bytes = format switch
        {
            "jpeg" => [0xff, 0xd8, 0xff, 0xd9],
            "png" => [137, 80, 78, 71, 13, 10, 26, 10],
            "webp" => "RIFF0000WEBP"u8.ToArray(),
            _ => "GIF89a"u8.ToArray()
        };
        Assert.Equal(mediaType, Application.Common.PhotoMediaType.Detect(bytes));
        var directory = Directory.CreateTempSubdirectory("drift-preview-format-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var at = DateTimeOffset.UtcNow.AddMinutes(-2);
            var first = new Bottle { Id = Guid.NewGuid(), BottleNo = "first", AuthorUserId = 1, CreatedAt = at, Content = "one" };
            var second = new Bottle { Id = Guid.NewGuid(), BottleNo = "second", AuthorUserId = 2, CreatedAt = at, Content = "two" };
            await store.AddPhotoBottleAsync(first, "first", new string('A', 64), [new string('A', 22)], ct);
            await store.AddPhotoBottleAsync(second, "second", Convert.ToHexString(SHA256.HashData(bytes)), ["5" + new string('A', 21)], ct);
            var result = await PendingPhotoPreview.ReadAsync(store, second.Id, (_, _) => Task.FromResult(bytes), _ => Task.CompletedTask, ct);
            Assert.Equal(bytes, result);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("approve")]
    [InlineData("none")]
    [InlineData("tamper")]
    public async Task Preview_rechecks_pending_photo_after_download(string action)
    {
        var directory = Directory.CreateTempSubdirectory("drift-preview-race-");
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
            { DataSource = Path.Combine(directory.FullName, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var ct = CancellationToken.None;
            var now = DateTimeOffset.UtcNow.AddMinutes(-2);
            var first = new Bottle { Id = Guid.NewGuid(), BottleNo = "first", AuthorUserId = 101, Content = "one", CreatedAt = now };
            var second = new Bottle { Id = Guid.NewGuid(), BottleNo = "second", AuthorUserId = 102, Content = "two", CreatedAt = now };
            byte[] jpeg = [0xff, 0xd8, 0xff, 0xd9];
            var hash = Convert.ToHexString(SHA256.HashData(jpeg));
            var fingerprints = new[] { new string('A', 22) };
            await store.AddPhotoBottleAsync(first, "file", new string('a', 64), fingerprints, ct);
            var nearMatch = new[] { "5" + new string('A', 21) };
            var pending = await store.AddPhotoBottleAsync(second, "other", hash, nearMatch, ct);
            Assert.Equal(PhotoBottleStatus.Quarantined, pending.Status);
            var audited = false;
            var bytes = await PendingPhotoPreview.ReadAsync(store, second.Id, async (file, token) =>
            {
                Assert.Equal("other", file);
                if (action == "delete") Assert.True(await store.ResolvePhotoBottleAsync(second.Id, false, token));
                if (action == "approve") Assert.True(await store.ResolvePhotoBottleAsync(second.Id, true, token));
                return action == "tamper" ? [0xff, 0xd8, 0x00, 0xd9] : jpeg;
            }, _ => { audited = true; return Task.CompletedTask; }, ct);
            Assert.Equal(action == "none", audited);
            Assert.Equal(action != "none", bytes is null);
        }
        finally { directory.Delete(recursive: true); }
    }
}
