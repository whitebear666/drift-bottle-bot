using System.Text.Json;
using Application.Administration;
using Application.Bottles.Contracts;
using Application.Conversations.Contracts;
using Application.Risk.Contracts;
using Application.Users;
using Application.Users.Contracts;
using Domain.Bottles;
using Domain.Conversations;
using Microsoft.Data.Sqlite;

namespace Infrastructure.Sqlite;

public sealed class SqliteStore : IBottleRepository, IPickupRepository, IUserStateRepository, IAdminRepository,
    IReportRepository, IUserBlockRepository, IBanRepository,
    IConversationThreadRepository, IConversationMessageRepository
{
    private readonly string _connectionString;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public SqliteStore(string connectionString) => _connectionString = connectionString;

    private SqliteConnection Open() => new(_connectionString);

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var db = Open();
        await db.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS Bottles(Id TEXT PRIMARY KEY, BottleNo TEXT NOT NULL UNIQUE COLLATE NOCASE, AuthorUserId INTEGER NOT NULL, Content TEXT NOT NULL, CreatedAt TEXT NOT NULL, IsDeleted INTEGER NOT NULL, DeletedAt TEXT);
            CREATE INDEX IF NOT EXISTS IX_Bottles_Author_Created ON Bottles(AuthorUserId, CreatedAt DESC);
            CREATE TABLE IF NOT EXISTS Pickups(PickerUserId INTEGER NOT NULL, BottleId TEXT NOT NULL, PickedAt TEXT NOT NULL, PRIMARY KEY(PickerUserId, BottleId));
            CREATE INDEX IF NOT EXISTS IX_Pickups_Bottle ON Pickups(BottleId);
            CREATE TABLE IF NOT EXISTS Likes(UserId INTEGER NOT NULL, BottleId TEXT NOT NULL, PRIMARY KEY(UserId, BottleId));
            CREATE TABLE IF NOT EXISTS UserStates(UserId INTEGER PRIMARY KEY, Json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Reports(ReporterUserId INTEGER NOT NULL, TargetAuthorUserId INTEGER NOT NULL, BottleId TEXT NOT NULL, ReportedAt TEXT NOT NULL, PRIMARY KEY(ReporterUserId, TargetAuthorUserId));
            CREATE TABLE IF NOT EXISTS Blocks(BlockerUserId INTEGER NOT NULL, BlockedUserId INTEGER NOT NULL, BlockedAt TEXT NOT NULL, PRIMARY KEY(BlockerUserId, BlockedUserId));
            CREATE TABLE IF NOT EXISTS Bans(UserId INTEGER PRIMARY KEY, UntilUtc TEXT NOT NULL, Reason TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS AdminAudit(Id INTEGER PRIMARY KEY AUTOINCREMENT, AdminUserId INTEGER NOT NULL, Action TEXT NOT NULL, Target TEXT NOT NULL, Details TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS ReportReviews(BottleId TEXT NOT NULL, AuthorUserId INTEGER NOT NULL, ReviewedBy INTEGER NOT NULL, ReviewedAtUtc TEXT NOT NULL, PRIMARY KEY(BottleId, AuthorUserId));
            CREATE TABLE IF NOT EXISTS Feedback(Id INTEGER PRIMARY KEY AUTOINCREMENT, UserId INTEGER NOT NULL, Category TEXT NOT NULL, Content TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL, IsResolved INTEGER NOT NULL DEFAULT 0, ResolvedBy INTEGER, ResolvedAtUtc TEXT);
            CREATE TABLE IF NOT EXISTS Threads(Id TEXT PRIMARY KEY, BottleId TEXT NOT NULL, AuthorUserId INTEGER NOT NULL, PickerUserId INTEGER NOT NULL, CreatedAtUtc TEXT NOT NULL, LastMessageAtUtc TEXT NOT NULL, UNIQUE(BottleId, PickerUserId));
            CREATE TABLE IF NOT EXISTS Messages(Id TEXT PRIMARY KEY, ThreadId TEXT NOT NULL, FromUserId INTEGER NOT NULL, ToUserId INTEGER NOT NULL, Content TEXT NOT NULL, CreatedAtUtc TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_Messages_Thread ON Messages(ThreadId, CreatedAtUtc);
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> BottleNoExistsAsync(string bottleNo, CancellationToken ct)
        => await ScalarLong("SELECT COUNT(*) FROM Bottles WHERE BottleNo=$v", ct, ("$v", bottleNo)) > 0;

    public async Task AddAsync(Bottle bottle, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO Bottles VALUES($id,$no,$author,$content,$created,0,NULL)";
        Add(cmd, ("$id", Id(bottle.Id)), ("$no", bottle.BottleNo), ("$author", bottle.AuthorUserId), ("$content", bottle.Content), ("$created", Dt(bottle.CreatedAt)));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    async Task<Bottle?> IBottleRepository.GetByIdAsync(Guid bottleId, CancellationToken ct) => await FindBottle("Id", Id(bottleId), ct);
    public async Task<Bottle?> GetByNoAsync(string bottleNo, CancellationToken ct) => await FindBottle("BottleNo", bottleNo, ct);

    private async Task<Bottle?> FindBottle(string column, string value, CancellationToken ct)
    {
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT Id,BottleNo,AuthorUserId,Content,CreatedAt,IsDeleted,DeletedAt FROM Bottles WHERE {column}=$v";
        cmd.Parameters.AddWithValue("$v", value);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new Bottle { Id = Guid.Parse(r.GetString(0)), BottleNo = r.GetString(1), AuthorUserId = r.GetInt64(2), Content = r.GetString(3), CreatedAt = ParseDt(r.GetString(4)), IsDeleted = r.GetInt64(5) != 0, DeletedAt = r.IsDBNull(6) ? null : ParseDt(r.GetString(6)) };
    }

    public async Task<IReadOnlyList<Bottle>> ListByAuthorAsync(long authorUserId, int skip, int take, CancellationToken ct)
    {
        var result = new List<Bottle>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,BottleNo,AuthorUserId,Content,CreatedAt,IsDeleted,DeletedAt FROM Bottles WHERE AuthorUserId=$u AND IsDeleted=0 ORDER BY CreatedAt DESC LIMIT $take OFFSET $skip";
        Add(cmd, ("$u", authorUserId), ("$take", take), ("$skip", skip));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result.Add(new Bottle { Id=Guid.Parse(r.GetString(0)), BottleNo=r.GetString(1), AuthorUserId=r.GetInt64(2), Content=r.GetString(3), CreatedAt=ParseDt(r.GetString(4)), IsDeleted=false, DeletedAt=null });
        return result;
    }

    public async Task<bool> DeleteByIdAsync(Guid bottleId, long authorUserId, DateTimeOffset deletedAtUtc, CancellationToken ct)
        => await Execute("UPDATE Bottles SET IsDeleted=1,DeletedAt=$d WHERE Id=$id AND AuthorUserId=$u", ct, ("$d", Dt(deletedAtUtc)), ("$id", Id(bottleId)), ("$u", authorUserId)) > 0;

    public async Task<IReadOnlyList<Bottle>> ListEligibleForPickupAsync(DateTimeOffset nowUtc, DateTimeOffset expireBeforeUtc, CancellationToken ct)
    {
        var result = new List<Bottle>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,BottleNo,AuthorUserId,Content,CreatedAt FROM Bottles WHERE IsDeleted=0 AND CreatedAt >= $expire AND CreatedAt <= $now";
        Add(cmd, ("$expire", Dt(expireBeforeUtc)), ("$now", Dt(nowUtc)));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result.Add(new Bottle { Id=Guid.Parse(r.GetString(0)), BottleNo=r.GetString(1), AuthorUserId=r.GetInt64(2), Content=r.GetString(3), CreatedAt=ParseDt(r.GetString(4)) });
        return result;
    }

    public Task<int> DeleteAllByAuthorAsync(long authorUserId, DateTimeOffset deletedAtUtc, CancellationToken ct) => Execute("UPDATE Bottles SET IsDeleted=1,DeletedAt=$d WHERE AuthorUserId=$u AND IsDeleted=0", ct, ("$d", Dt(deletedAtUtc)), ("$u", authorUserId));
    public Task<int> DeleteExpiredAsync(DateTimeOffset expireBeforeUtc, DateTimeOffset deletedAtUtc, CancellationToken ct) => Execute("UPDATE Bottles SET IsDeleted=1,DeletedAt=$d WHERE CreatedAt < $e AND IsDeleted=0", ct, ("$d", Dt(deletedAtUtc)), ("$e", Dt(expireBeforeUtc)));

    public Task<bool> HasPickedAsync(long pickerUserId, Guid bottleId, CancellationToken ct) => Exists("SELECT 1 FROM Pickups WHERE PickerUserId=$u AND BottleId=$b", ct, ("$u", pickerUserId), ("$b", Id(bottleId)));
    public async Task RecordPickupAsync(long pickerUserId, Guid bottleId, DateTimeOffset pickedAtUtc, CancellationToken ct) => await Execute("INSERT OR IGNORE INTO Pickups VALUES($u,$b,$t)", ct, ("$u", pickerUserId), ("$b", Id(bottleId)), ("$t", Dt(pickedAtUtc)));
    public Task<int> CountPickupsAsync(Guid bottleId, CancellationToken ct) => ScalarInt("SELECT COUNT(*) FROM Pickups WHERE BottleId=$b", ct, ("$b", Id(bottleId)));
    public Task<bool> HasLikedAsync(long userId, Guid bottleId, CancellationToken ct) => Exists("SELECT 1 FROM Likes WHERE UserId=$u AND BottleId=$b", ct, ("$u", userId), ("$b", Id(bottleId)));
    public async Task<bool> AddLikeAsync(long userId, Guid bottleId, CancellationToken ct) => await Execute("INSERT OR IGNORE INTO Likes VALUES($u,$b)", ct, ("$u", userId), ("$b", Id(bottleId))) > 0;
    public Task<int> CountLikesAsync(Guid bottleId, CancellationToken ct) => ScalarInt("SELECT COUNT(*) FROM Likes WHERE BottleId=$b", ct, ("$b", Id(bottleId)));

    public async Task<UserState> GetAsync(long userId, CancellationToken ct)
    {
        var json = await ScalarText("SELECT Json FROM UserStates WHERE UserId=$u", ct, ("$u", userId));
        return json is null ? new UserState { UserId=userId } : JsonSerializer.Deserialize<UserState>(json, JsonOptions)!;
    }
    public async Task SaveAsync(UserState state, CancellationToken ct) => await Execute("INSERT INTO UserStates VALUES($u,$j) ON CONFLICT(UserId) DO UPDATE SET Json=excluded.Json", ct, ("$u", state.UserId), ("$j", JsonSerializer.Serialize(state, JsonOptions)));

    public async Task<bool> AddReportAsync(long reporterUserId, long targetAuthorUserId, Guid bottleId, DateTimeOffset reportedAtUtc, CancellationToken ct) => await Execute("INSERT OR IGNORE INTO Reports VALUES($r,$a,$b,$t)", ct, ("$r", reporterUserId), ("$a", targetAuthorUserId), ("$b", Id(bottleId)), ("$t", Dt(reportedAtUtc))) > 0;
    public Task<int> CountDistinctReportersAsync(long targetAuthorUserId, CancellationToken ct) => ScalarInt("SELECT COUNT(DISTINCT ReporterUserId) FROM Reports WHERE TargetAuthorUserId=$u", ct, ("$u", targetAuthorUserId));
    public async Task<bool> AddBlockAsync(long blockerUserId, long blockedAuthorUserId, DateTimeOffset blockedAtUtc, CancellationToken ct) => await Execute("INSERT OR IGNORE INTO Blocks VALUES($b,$u,$t)", ct, ("$b", blockerUserId), ("$u", blockedAuthorUserId), ("$t", Dt(blockedAtUtc))) > 0;
    public Task<bool> IsBlockedAsync(long blockerUserId, long blockedAuthorUserId, CancellationToken ct) => Exists("SELECT 1 FROM Blocks WHERE BlockerUserId=$b AND BlockedUserId=$u", ct, ("$b", blockerUserId), ("$u", blockedAuthorUserId));
    public Task<int> CountDistinctBlockersAsync(long blockedAuthorUserId, CancellationToken ct) => ScalarInt("SELECT COUNT(DISTINCT BlockerUserId) FROM Blocks WHERE BlockedUserId=$u", ct, ("$u", blockedAuthorUserId));

    public async Task<DateTimeOffset?> GetBannedUntilAsync(long userId, CancellationToken ct)
    {
        var text = await ScalarText("SELECT UntilUtc FROM Bans WHERE UserId=$u", ct, ("$u", userId));
        return text is null ? null : ParseDt(text);
    }
    public async Task BanAsync(long userId, DateTimeOffset untilUtc, string reason, CancellationToken ct) => await Execute("INSERT INTO Bans VALUES($u,$t,$r) ON CONFLICT(UserId) DO UPDATE SET UntilUtc=excluded.UntilUtc,Reason=excluded.Reason", ct, ("$u", userId), ("$t", Dt(untilUtc)), ("$r", reason));
    public async Task UnbanAsync(long userId, CancellationToken ct) => await Execute("DELETE FROM Bans WHERE UserId=$u", ct, ("$u", userId));

    public async Task<IReadOnlyList<AdminReport>> ListReportsAsync(int skip, int take, CancellationToken ct)
    {
        var items = new List<AdminReport>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT r.BottleId,b.BottleNo,r.TargetAuthorUserId,r.ReporterUserId,b.Content,r.ReportedAt FROM Reports r JOIN Bottles b ON b.Id=r.BottleId LEFT JOIN ReportReviews v ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId WHERE b.IsDeleted=0 AND v.BottleId IS NULL ORDER BY r.ReportedAt DESC LIMIT $take OFFSET $skip";
        Add(cmd, ("$take", take), ("$skip", skip));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(new AdminReport(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetString(4), ParseDt(reader.GetString(5))));
        return items;
    }

    public async Task<bool> ReviewReportAsync(Guid bottleId, long authorUserId, long reviewerUserId, DateTimeOffset reviewedAtUtc, CancellationToken ct)
        => await Execute("INSERT OR IGNORE INTO ReportReviews(BottleId,AuthorUserId,ReviewedBy,ReviewedAtUtc) SELECT $b,$a,$r,$t WHERE EXISTS(SELECT 1 FROM Reports WHERE BottleId=$b AND TargetAuthorUserId=$a)", ct,
            ("$b", Id(bottleId)), ("$a", authorUserId), ("$r", reviewerUserId), ("$t", Dt(reviewedAtUtc))) > 0;

    public async Task<IReadOnlyList<Bottle>> SearchBottlesAsync(string query, int skip, int take, CancellationToken ct)
    {
        var items = new List<Bottle>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,BottleNo,AuthorUserId,Content,CreatedAt,IsDeleted,DeletedAt FROM Bottles WHERE ($q='' OR BottleNo LIKE $like OR Content LIKE $like OR CAST(AuthorUserId AS TEXT)=$q) ORDER BY CreatedAt DESC LIMIT $take OFFSET $skip";
        Add(cmd, ("$q", query), ("$like", $"%{query}%"), ("$take", take), ("$skip", skip));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(new Bottle { Id=Guid.Parse(reader.GetString(0)), BottleNo=reader.GetString(1), AuthorUserId=reader.GetInt64(2), Content=reader.GetString(3), CreatedAt=ParseDt(reader.GetString(4)), IsDeleted=reader.GetInt64(5) != 0, DeletedAt=reader.IsDBNull(6) ? null : ParseDt(reader.GetString(6)) });
        return items;
    }

    public async Task<AdminUserSummary> GetUserSummaryAsync(long userId, CancellationToken ct)
    {
        var active = await ScalarInt("SELECT COUNT(*) FROM Bottles WHERE AuthorUserId=$u AND IsDeleted=0", ct, ("$u", userId));
        var reports = await ScalarInt("SELECT COUNT(DISTINCT ReporterUserId) FROM Reports WHERE TargetAuthorUserId=$u", ct, ("$u", userId));
        var blocks = await ScalarInt("SELECT COUNT(DISTINCT BlockerUserId) FROM Blocks WHERE BlockedUserId=$u", ct, ("$u", userId));
        return new AdminUserSummary(userId, active, reports, blocks, await GetBannedUntilAsync(userId, ct));
    }

    public async Task<AdminDashboard> GetDashboardAsync(DateTimeOffset nowUtc, CancellationToken ct)
        => new(
            await ScalarInt("SELECT COUNT(*) FROM Bottles WHERE IsDeleted=0", ct),
            await ScalarInt("SELECT COUNT(*) FROM Reports r JOIN Bottles b ON b.Id=r.BottleId LEFT JOIN ReportReviews v ON v.BottleId=r.BottleId AND v.AuthorUserId=r.TargetAuthorUserId WHERE b.IsDeleted=0 AND v.BottleId IS NULL", ct),
            await ScalarInt("SELECT COUNT(*) FROM Bans WHERE UntilUtc>$now", ct, ("$now", Dt(nowUtc))),
            await ScalarInt("SELECT COUNT(*) FROM UserStates", ct));

    public async Task<bool> DeleteBottleAsync(Guid bottleId, DateTimeOffset deletedAtUtc, CancellationToken ct)
        => await Execute("UPDATE Bottles SET IsDeleted=1,DeletedAt=$d WHERE Id=$id AND IsDeleted=0", ct, ("$d", Dt(deletedAtUtc)), ("$id", Id(bottleId))) > 0;

    public async Task AddAuditAsync(long adminUserId, string action, string target, string details, DateTimeOffset createdAtUtc, CancellationToken ct)
        => await Execute("INSERT INTO AdminAudit(AdminUserId,Action,Target,Details,CreatedAtUtc) VALUES($admin,$action,$target,$details,$created)", ct,
            ("$admin", adminUserId), ("$action", action), ("$target", target), ("$details", details), ("$created", Dt(createdAtUtc)));

    public async Task<IReadOnlyList<AdminAuditEntry>> ListAuditAsync(int take, CancellationToken ct)
    {
        var items = new List<AdminAuditEntry>();
        await using var db = await Connected(ct);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,AdminUserId,Action,Target,Details,CreatedAtUtc FROM AdminAudit ORDER BY Id DESC LIMIT $take";
        cmd.Parameters.AddWithValue("$take", take);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new AdminAuditEntry(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), ParseDt(reader.GetString(5))));
        return items;
    }

    public async Task<long> AddFeedbackAsync(long userId, string category, string content, DateTimeOffset createdAtUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO Feedback(UserId,Category,Content,CreatedAtUtc) VALUES($u,$c,$x,$t); SELECT last_insert_rowid();";
        Add(cmd, ("$u", userId), ("$c", category), ("$x", content), ("$t", Dt(createdAtUtc)));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }

    public async Task<IReadOnlyList<UserFeedback>> ListFeedbackAsync(int skip, int take, bool unresolvedOnly, CancellationToken ct)
    {
        var items = new List<UserFeedback>(); await using var db = await Connected(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,UserId,Category,Content,CreatedAtUtc,IsResolved FROM Feedback WHERE ($unresolved=0 OR IsResolved=0) ORDER BY IsResolved,Id DESC LIMIT $take OFFSET $skip";
        Add(cmd, ("$unresolved", unresolvedOnly ? 1 : 0), ("$take", take), ("$skip", skip)); await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new UserFeedback(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), ParseDt(reader.GetString(4)), reader.GetInt64(5) != 0));
        return items;
    }

    public async Task<bool> ResolveFeedbackAsync(long feedbackId, long adminUserId, DateTimeOffset resolvedAtUtc, CancellationToken ct)
        => await Execute("UPDATE Feedback SET IsResolved=1,ResolvedBy=$a,ResolvedAtUtc=$t WHERE Id=$id AND IsResolved=0", ct, ("$a", adminUserId), ("$t", Dt(resolvedAtUtc)), ("$id", feedbackId)) > 0;

    async Task<ConversationThread?> IConversationThreadRepository.GetByIdAsync(Guid threadId, CancellationToken ct)
    {
        await using var db = await Connected(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT Id,BottleId,AuthorUserId,PickerUserId,CreatedAtUtc,LastMessageAtUtc FROM Threads WHERE Id=$id"; cmd.Parameters.AddWithValue("$id", Id(threadId));
        await using var r = await cmd.ExecuteReaderAsync(ct); if (!await r.ReadAsync(ct)) return null;
        return new ConversationThread { Id=Guid.Parse(r.GetString(0)), BottleId=Guid.Parse(r.GetString(1)), AuthorUserId=r.GetInt64(2), PickerUserId=r.GetInt64(3), CreatedAtUtc=ParseDt(r.GetString(4)), LastMessageAtUtc=ParseDt(r.GetString(5)) };
    }
    public async Task<ConversationThread> GetOrCreateAsync(Guid bottleId, long authorUserId, long pickerUserId, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var db = await Connected(ct); await using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO Threads VALUES($id,$b,$a,$p,$c,$c)";
        var id = Guid.NewGuid(); Add(cmd, ("$id", Id(id)), ("$b", Id(bottleId)), ("$a", authorUserId), ("$p", pickerUserId), ("$c", Dt(nowUtc)));
        await cmd.ExecuteNonQueryAsync(ct);
        await using var find = db.CreateCommand(); find.CommandText = "SELECT Id,BottleId,AuthorUserId,PickerUserId,CreatedAtUtc,LastMessageAtUtc FROM Threads WHERE BottleId=$b AND PickerUserId=$p"; Add(find, ("$b", Id(bottleId)), ("$p", pickerUserId));
        await using var r = await find.ExecuteReaderAsync(ct); await r.ReadAsync(ct);
        return new ConversationThread { Id=Guid.Parse(r.GetString(0)), BottleId=Guid.Parse(r.GetString(1)), AuthorUserId=r.GetInt64(2), PickerUserId=r.GetInt64(3), CreatedAtUtc=ParseDt(r.GetString(4)), LastMessageAtUtc=ParseDt(r.GetString(5)) };
    }
    public async Task TouchAsync(Guid threadId, DateTimeOffset nowUtc, CancellationToken ct) => await Execute("UPDATE Threads SET LastMessageAtUtc=$t WHERE Id=$id", ct, ("$t", Dt(nowUtc)), ("$id", Id(threadId)));
    public async Task AddAsync(ConversationMessage message, CancellationToken ct) => await Execute("INSERT INTO Messages VALUES($id,$thread,$from,$to,$content,$created)", ct, ("$id", Id(message.Id)), ("$thread", Id(message.ThreadId)), ("$from", message.FromUserId), ("$to", message.ToUserId), ("$content", message.Content), ("$created", Dt(message.CreatedAtUtc)));

    private async Task<SqliteConnection> Connected(CancellationToken ct) { var db=Open(); await db.OpenAsync(ct); return db; }
    private async Task<int> Execute(string sql, CancellationToken ct, params (string Name, object Value)[] args) { await using var db=await Connected(ct); await using var cmd=db.CreateCommand(); cmd.CommandText=sql; Add(cmd,args); return await cmd.ExecuteNonQueryAsync(ct); }
    private async Task<long> ScalarLong(string sql, CancellationToken ct, params (string Name, object Value)[] args) { await using var db=await Connected(ct); await using var cmd=db.CreateCommand(); cmd.CommandText=sql; Add(cmd,args); return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)); }
    private async Task<int> ScalarInt(string sql, CancellationToken ct, params (string Name, object Value)[] args) => checked((int)await ScalarLong(sql,ct,args));
    private async Task<string?> ScalarText(string sql, CancellationToken ct, params (string Name, object Value)[] args) { await using var db=await Connected(ct); await using var cmd=db.CreateCommand(); cmd.CommandText=sql; Add(cmd,args); return await cmd.ExecuteScalarAsync(ct) as string; }
    private async Task<bool> Exists(string sql, CancellationToken ct, params (string Name, object Value)[] args) => await ScalarLong($"SELECT COUNT(*) FROM ({sql})",ct,args)>0;
    private static void Add(SqliteCommand cmd, params (string Name, object Value)[] args) { foreach (var (name,value) in args) cmd.Parameters.AddWithValue(name,value); }
    private static string Id(Guid id) => id.ToString("D");
    private static string Dt(DateTimeOffset dt) => dt.ToUniversalTime().ToString("O");
    private static DateTimeOffset ParseDt(string value) => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
}
