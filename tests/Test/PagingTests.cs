using Application.Common;
using Application.Administration;
using Infrastructure.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Test;

public sealed class PagingTests
{
    [Fact]
    public async Task Admin_lists_handle_extreme_page_values()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"drift-admin-pages-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new SqliteStore(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory, "test.db"), Pooling = false }.ToString());
            await store.InitializeAsync();
            var admin = new AdminService(store, store, store, new SystemClock());
            var ct = CancellationToken.None;
            Assert.Empty(await admin.ListPhotoReviewQueueAsync(int.MaxValue, int.MaxValue, ct));
            Assert.Empty(await admin.ListReportsAsync(int.MinValue, 0, ct));
            Assert.Empty(await admin.SearchBottlesAsync("", int.MaxValue, 50, ct));
            Assert.Empty(await admin.ListFeedbackAsync(int.MaxValue, 50, true, ct));
            Assert.Empty(await admin.ListConversationReportsAsync(int.MaxValue, 50, ct));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
    [Theory]
    [InlineData(int.MinValue, 1)]
    [InlineData(0, 1)]
    [InlineData(7, 7)]
    [InlineData(int.MaxValue, Paging.MaxPage)]
    public void PagesAreBounded(int input, int expected)
    {
        Assert.Equal(expected, Paging.NormalizePage(input));
        Assert.Equal((expected - 1) * 10, Paging.Offset(input, 10));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public void InvalidPageSizesAreRejected(int size)
        => Assert.Throws<ArgumentOutOfRangeException>(() => Paging.Offset(1, size));
}
