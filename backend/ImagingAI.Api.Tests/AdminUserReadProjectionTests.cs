using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.RegularExpressions;
using ImagingAI.Api.Contracts.AdminUsers;
using ImagingAI.Api.Data;
using ImagingAI.Api.Services.AdminUsers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

internal static class AdminUserReadProjectionTests
{
    private static readonly AdminUserListQuery FilteredQuery =
        new(Search: "中%_!\\ABC", RoleCode: "SYSTEM_ADMIN", IsActive: false, Page: 3, PageSize: 2);

    internal static void Register(Action<string, Func<Task>> register)
    {
        register("Phase844_sql_projection", SqlProjection);
        register("Phase844_sql_search_filters_order_and_paging", SqlSearch);
        register("Phase844_isolated_count_and_page_same_read_only_transaction", ListTransaction);
        register("Phase844_isolated_empty_page_preserves_count", EmptyPage);
        register("Phase844_isolated_detail_dto_and_not_found", Detail);
        register("Phase844_isolated_role_projection", Roles);
        register("Phase844_invalid_input_issues_no_commands", InvalidInput);
    }

    private static void Check(bool condition, string assertion)
    {
        if (!condition)
        {
            Console.WriteLine("Phase844 assertion: " + assertion);
            throw new InvalidOperationException(assertion);
        }
    }

    private static ImagingAiDbContext Context(OfflineConnection connection, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<ImagingAiDbContext>().UseNpgsql(connection)
            .AddInterceptors(interceptors).Options);

    private static string SelectList(string sql) =>
        Regex.Match(sql, @"(?im)^SELECT\s+(.+)$").Groups[1].Value.Trim();

    private static string[] ProjectionColumns(string sql) => SelectList(sql)
        .Split(", ", StringSplitOptions.TrimEntries)
        .Select(field => Regex.Replace(field, @"^\w+\.", ""))
        .ToArray();

    private static void CheckSqlProjection(string sql, bool detail)
    {
        var projection = ProjectionColumns(sql);
        string[] fields = ["user_id", "username", "display_name", "is_active", "role_code", "role_name",
            "role_code", "role_name", "email IS NOT NULL", "email_verified_at", "last_login_at"];
        if (detail)
            fields = [.. fields, "development_admitted", "password_initialized", "auth_version"];
        Check(projection.SequenceEqual(fields), "Unexpected account projection columns");
        CheckSafeRead(sql);
    }

    private static void CheckSafeRead(string sql)
    {
        Check(!Regex.IsMatch(sql, @"(?i)\b(password_hash|otp|smtp)\b"), "Unexpected secret column");
        Check(!Regex.IsMatch(SelectList(sql), @"(^|,\s*)(\w+\.)?\*"), "Wildcard projection");
        Check(!ProjectionColumns(sql).Contains("email"), "Raw email projection");
    }

    private static IQueryable<EfAdminUserReadStore.UserRow> Page(ImagingAiDbContext db, AdminUserListQuery query) =>
        EfAdminUserReadStore.PageQuery(EfAdminUserReadStore.Filter(db, query),
            (query.Page - 1) * query.PageSize, query.PageSize);

    private static Task SqlProjection()
    {
        using var connection = new OfflineConnection();
        using var db = Context(connection);
        var list = Page(db, FilteredQuery).ToQueryString();
        var detail = EfAdminUserReadStore.DetailQuery(db, 27).ToQueryString();
        var roles = EfAdminUserReadStore.RoleQuery(db).ToQueryString();
        CheckSqlProjection(list, detail: false);
        CheckSqlProjection(detail, detail: true);
        Check(ProjectionColumns(roles).SequenceEqual(new[] { "role_code", "role_name" }), "Unexpected role projection");
        CheckSafeRead(roles);
        Check(detail.Contains("LEFT JOIN system.role", StringComparison.Ordinal), "Optional role join missing");
        Check(connection.OpenCount == 0, "ToQueryString opened a connection");
        return Task.CompletedTask;
    }

    private static Task SqlSearch()
    {
        using var connection = new OfflineConnection();
        using var db = Context(connection);
        var sql = Page(db, FilteredQuery).ToQueryString();
        Check(sql.Contains("lower(u.username COLLATE \"C\") LIKE lower(", StringComparison.Ordinal), "Username normalization missing");
        Check(sql.Contains(" ESCAPE ", StringComparison.Ordinal) &&
              sql.Contains("u.display_name LIKE @", StringComparison.Ordinal), "Literal display-name search missing");
        Check(sql.Contains("LEFT JOIN system.role", StringComparison.Ordinal) &&
              Regex.Matches(sql, @"role_code = @").Count == 2, "Both role filters required");
        Check(Regex.IsMatch(sql, @"\bu\.is_active\s*=\s*@"), "Active-state parameter missing");
        Check(sql.Contains("ORDER BY lower(u.username COLLATE \"C\"), u.user_id", StringComparison.Ordinal), "Stable sort missing");
        Check(Regex.IsMatch(sql, @"LIMIT @\w+ OFFSET @\w+"), "Pagination parameters missing");
        Check(!Page(db, new()).ToQueryString().Contains("WHERE", StringComparison.Ordinal), "Unspecified filters applied");
        Check(Page(db, new(IsActive: true)).ToQueryString().Contains("u.is_active = @", StringComparison.Ordinal), "Active filter missing");
        return Task.CompletedTask;
    }

    private static async Task ListTransaction()
    {
        using var connection = new OfflineConnection();
        var capture = new Capture(Count(13), Users(detail: false, identifier: 3, username: "fixture-reviewer"));
        await using var db = Context(connection, capture);
        var result = await new EfAdminUserReadStore(db).ListAsync(FilteredQuery, default);

        Check(result.TotalCount == 13 && result.Items.Count == 1 && result.Items[0].UserId == 3 &&
              !result.Items[0].IsActive && result.Page == 3 && result.PageSize == 2, "Incorrect page response");
        Check(result.Items[0].Email.State == "pendingVerification" &&
              result.Items[0].Email.MaskedAddress == "***@***", "Incorrect masked pending email");

        Check(capture.Calls.Count == 3, "Expected transaction setup, count and page commands");
        var setup = capture.Calls[0];
        var count = capture.Calls[1];
        var page = capture.Calls[2];
        if (Environment.GetEnvironmentVariable("PHASE844_PRINT_SQL") == "1")
        {
            Console.WriteLine("Phase844 SQL count:\n" + count.Sql);
            Console.WriteLine("Phase844 SQL page:\n" + page.Sql);
        }
        Check(setup.Sql == "SET TRANSACTION READ ONLY" && setup.Kind == "nonquery" &&
              count.Kind == "reader" && page.Kind == "reader", "Incorrect read-only command order");
        Check(connection.Transactions.Count == 1 && setup.Transaction is OfflineTransaction tx &&
              tx.IsolationLevel == IsolationLevel.RepeatableRead &&
              ReferenceEquals(count.Transaction, tx) && ReferenceEquals(page.Transaction, tx) &&
              tx.Rollbacks == 1, "Commands did not share one rolled-back repeatable-read transaction");
        Check(SelectList(count.Sql) == "count(*)", "Unexpected count projection");
        CheckSqlProjection(page.Sql, detail: false);
        Check(Predicate(count.Sql) == Predicate(page.Sql), "Count/page predicates differ");
        Check(count.Parameters.Values.All(value => page.Parameters.Values.Contains(value)), "Count/page parameter values differ");
        Check(page.Parameters.Values.Contains("%中!%!_!!\\ABC%") &&
              page.Parameters.Values.Contains(false) && page.Parameters.Values.Contains("SYSTEM_ADMIN"), "Filters were not safely bound");
        Check(page.Parameters.Values.Contains(2) && page.Parameters.Values.Contains(4), "Page offset/size missing");
        Check(!page.Sql.Contains("中", StringComparison.Ordinal), "Search input embedded in SQL text");
    }

    private static string Predicate(string sql) =>
        Regex.Replace(Regex.Match(sql, @"(?s)\bWHERE\s+(.+?)(?:\s+ORDER BY|$)").Groups[1].Value,
            @"\s+", " ").Trim();

    private static async Task EmptyPage()
    {
        using var connection = new OfflineConnection();
        var capture = new Capture(Count(5), Users(detail: false));
        await using var db = Context(connection, capture);
        var result = await new EfAdminUserReadStore(db).ListAsync(new(Page: 9), default);
        Check(result.Items.Count == 0 && result.TotalCount == 5 && result.Page == 9, "Empty page lost its total count");
        Check(capture.Calls[2].Parameters.Values.Contains(200), "Unexpected empty-page offset");
    }

    private static async Task Detail()
    {
        using var connection = new OfflineConnection();
        var capture = new Capture(Users(detail: true, identifier: 27, username: "DEV_UPLOADER"),
            Users(detail: true), Users(detail: true, identifier: 28, username: "fixture-user"));
        await using var db = Context(connection, capture);
        var store = new EfAdminUserReadStore(db);
        var result = await store.GetAsync(27, default);
        var missing = await store.GetAsync(99, default);
        var other = await store.GetAsync(28, default);
        Check(result is { User: { IsProtectedServiceAccount: true, DevelopmentAdmitted: true,
                   PasswordInitialized: false }, AuthVersion: 6 } &&
              result.User.Email.State == "verified" && result.User.Email.MaskedAddress == "***@***" &&
              result.User.Email.VerifiedAt?.Offset == TimeSpan.Zero && result.User.SecondaryRole?.Code == "MEDICAL_REVIEWER",
              "Incorrect detail DTO");
        Check(other is { User: { IsProtectedServiceAccount: false } } &&
              other.User.Email.State == "unbound" && other.User.Email.MaskedAddress is null, "Unbound email leaked");
        Check(missing is null, "Missing user was not returned as null");
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Check(!json.Contains("authVersion", StringComparison.OrdinalIgnoreCase), "Internal version serialized");
        Check(capture.Calls[0].Parameters.Values.Contains(27L), "Detail ID was not bound");
        CheckSqlProjection(capture.Calls[0].Sql, detail: true);
        if (Environment.GetEnvironmentVariable("PHASE844_PRINT_SQL") == "1")
            Console.WriteLine("Phase844 SQL detail:\n" + capture.Calls[0].Sql);
    }

    private static async Task Roles()
    {
        using var connection = new OfflineConnection();
        var roles = Table(typeof(string), typeof(string));
        roles.Rows.Add("MEDICAL_REVIEWER", "Reviewer");
        roles.Rows.Add("SYSTEM_ADMIN", "Administrator");
        var capture = new Capture(roles);
        await using var db = Context(connection, capture);
        var result = await new EfAdminUserReadStore(db).ListRolesAsync(default);
        var sql = capture.Calls.Single().Sql;
        Check(ProjectionColumns(sql).SequenceEqual(new[] { "role_code", "role_name" }), "Role SQL projection differs");
        Check(Regex.IsMatch(sql, @"WHERE r\.role_code IN \('SYSTEM_ADMIN', 'MEDICAL_REVIEWER'\)") &&
              sql.Contains("ORDER BY r.role_code COLLATE \"C\"", StringComparison.Ordinal), "Role allowlist or sort missing");
        Check(result.Items.Select(role => role.Code).SequenceEqual(new[] { "MEDICAL_REVIEWER", "SYSTEM_ADMIN" }), "Role DTO mismatch");
        if (Environment.GetEnvironmentVariable("PHASE844_PRINT_SQL") == "1")
            Console.WriteLine("Phase844 SQL roles:\n" + sql);
    }

    private static async Task InvalidInput()
    {
        using var connection = new OfflineConnection();
        var capture = new Capture();
        await using var db = Context(connection, capture);
        var store = new EfAdminUserReadStore(db);
        var rejected = 0;
        try { await store.ListAsync(new(Page: 0), default); }
        catch (ArgumentException) { rejected++; }
        try { await store.GetAsync(0, default); }
        catch (ArgumentOutOfRangeException) { rejected++; }
        Check(rejected == 2 && connection.OpenCount == 0 && capture.Calls.Count == 0, "Invalid input reached the database");
    }

    private static DataTable Table(params Type[] types)
    {
        var table = new DataTable();
        foreach (var type in types)
            table.Columns.Add(new DataColumn($"c{table.Columns.Count}", type)
            {
                DateTimeMode = type == typeof(DateTime) ? DataSetDateTime.Utc : DataSetDateTime.UnspecifiedLocal
            });
        return table;
    }

    private static DataTable Count(long count)
    {
        var table = Table(typeof(long));
        table.Rows.Add(count);
        return table;
    }

    private static DataTable Users(bool detail, long? identifier = null, string? username = null)
    {
        Type[] types = [typeof(long), typeof(string), typeof(string), typeof(bool), typeof(string), typeof(string),
            typeof(string), typeof(string), typeof(bool), typeof(DateTime), typeof(DateTime)];
        var table = Table(detail ? [.. types, typeof(bool), typeof(bool), typeof(long)] : types);
        if (identifier.HasValue)
        {
            var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            object?[] values = [identifier.Value, username, "Fixture", detail, "SYSTEM_ADMIN", "Admin",
                "MEDICAL_REVIEWER", "Reviewer", identifier != 28, identifier == 27 ? time : DBNull.Value, time];
            table.Rows.Add(detail ? [.. values, true, false, 6L] : values);
        }
        return table;
    }

    private sealed record Call(string Kind, string Sql, Dictionary<string, object?> Parameters, DbTransaction? Transaction);

    private sealed class Capture(params DataTable[] results) : DbCommandInterceptor
    {
        private readonly Queue<DataTable> readers = new(results);
        internal List<Call> Calls { get; } = [];

        private void Record(string kind, DbCommand command) =>
            Calls.Add(new(kind, command.CommandText,
                command.Parameters.Cast<DbParameter>().ToDictionary(p => p.ParameterName, p => p.Value), command.Transaction));

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Record("reader", command);
            Check(command.CommandText.StartsWith("SELECT ", StringComparison.Ordinal), "Unexpected non-SELECT reader command");
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(readers.Dequeue().CreateDataReader()));
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Record("nonquery", command);
            Check(command.CommandText == "SET TRANSACTION READ ONLY", "Unexpected non-query command");
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0));
        }
    }

    // The provider builds real Npgsql parameters, but the fake transport cannot perform network IO.
    private sealed class OfflineConnection : DbConnection
    {
        private ConnectionState state;
        internal List<OfflineTransaction> Transactions { get; } = [];
        internal int OpenCount { get; private set; }
        [AllowNull] public override string ConnectionString { get; set; } = "Host=127.0.0.1;Port=1;Database=offline";
        public override string Database => "offline";
        public override string DataSource => "offline";
        public override string ServerVersion => "18.6";
        public override ConnectionState State => state;
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        public override void Close() => state = ConnectionState.Closed;
        public override void Open() { OpenCount++; state = ConnectionState.Open; }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
        {
            var transaction = new OfflineTransaction(this, isolationLevel);
            Transactions.Add(transaction);
            return transaction;
        }

        protected override DbCommand CreateDbCommand() => new OfflineCommand(this);
    }

    private sealed class OfflineTransaction(DbConnection connection, IsolationLevel isolationLevel) : DbTransaction
    {
        internal int Rollbacks { get; private set; }
        public override IsolationLevel IsolationLevel => isolationLevel;
        protected override DbConnection DbConnection => connection;
        public override void Commit() => throw new InvalidOperationException("Unexpected commit");
        public override void Rollback() => Rollbacks++;
    }

    private sealed class OfflineCommand(DbConnection connection) : DbCommand
    {
        private readonly NpgsqlCommand parameters = new();
        [AllowNull] public override string CommandText { get; set; } = "";
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbParameterCollection DbParameterCollection => parameters.Parameters;
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() => throw new NotSupportedException();
        public override void Prepare() => throw new NotSupportedException();
        public override int ExecuteNonQuery() => throw new InvalidOperationException("Unintercepted non-query");
        public override object ExecuteScalar() => throw new InvalidOperationException("Unintercepted scalar");
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            throw new InvalidOperationException("Unintercepted reader");
        protected override DbParameter CreateDbParameter() => new NpgsqlParameter();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                parameters.Dispose();
            base.Dispose(disposing);
        }
    }
}
