using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Contracts.AdminUsers;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models;
using ImagingAI.Api.Services;
using ImagingAI.Api.Services.AdminUsers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

internal static class AdminUserWriteLiveVerification
{
    private const string TargetUsername = "413570359";
    private const long FixedTargetId = 4;
    private const string Origin = "https://localhost:7090";
    private static readonly IPAddress Source = IPAddress.Loopback;
    private static readonly IOptions<JsonOptions> Json = Options.Create(new JsonOptions());
    private static readonly DevelopmentEnvironment Environment = new();

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is ["--offline"])
            return await RunOfflineAsync();

        var preflight = args is ["--preflight"];
        var approvedId = 0L;
        var write = args is ["--execute", _, "APPROVE-DISPLAY-NAME-AND-THREE-AUDITS"] &&
            long.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out approvedId) && approvedId == FixedTargetId;
        if (!preflight && !write)
        {
            Console.Error.WriteLine("Blocked. Use --offline, --preflight or the separately approved explicit execution command.");
            return 2;
        }

        var stage = "configuration";
        try
        {
            var root = Path.GetFullPath("backend/ImagingAI.Api");
            Require(File.Exists(Path.Combine(root, "ImagingAI.Api.csproj")), "run_from_repo_root");
            var config = new ConfigurationBuilder().SetBasePath(root)
                .AddJsonFile("appsettings.json").AddJsonFile("appsettings.Development.json", optional: true)
                .AddUserSecrets(typeof(AuthService).Assembly, optional: true).AddEnvironmentVariables().Build();
            var configured = new NpgsqlConnectionStringBuilder(config.GetConnectionString("DefaultConnection"));
            Require(configured.Host is "localhost" or "127.0.0.1" &&
                configured.Port == 5432 && configured.Database == "imaging_ai_db" &&
                configured.Username == "imaging_ai_user", "connection_identity");
            var connection = new NpgsqlConnectionStringBuilder
            {
                Host = "127.0.0.1", Port = configured.Port, Database = configured.Database,
                Username = configured.Username, Password = configured.Password, Pooling = false,
                SslMode = configured.SslMode,
                Timeout = 5, CommandTimeout = 15,
                Options = preflight ? "-c default_transaction_read_only=on" : ""
            }.ConnectionString;
            var harness = new Harness(connection);
            stage = "readonly_preflight";
            var initial = await harness.ReadBaselineAsync();
            await harness.CheckActorAsync(initial.ActorId);
            Console.WriteLine($"PREFLIGHT PASS target_user_id={initial.Id} active=true reviewer_only=true auth_version={initial.Version} original_name_is_null={initial.DisplayName is null}");
            Console.WriteLine($"PREFLIGHT PASS postgres=18.6 tables=17 sequences=16 qualified_admins=1 audit_trail={initial.AuditCount} read_only_rollback=true");
            Console.WriteLine("AGGREGATES accounts,clinical_report,patient,exception_queue,ocr_candidate_batch,processing_log,review_record,report_status,exception_status="
                + initial.BusinessCounts);
            if (preflight)
                return 0;

            stage = "fixed_target_and_local_backup";
            Require(initial.Id == approvedId, "approved_target_id");
            Require(initial.DisplayName is null && initial.Version == 1, "approved_original_state");
            // Back up the original value privately in pgAdmin before approving the run.
            Require(!Console.IsInputRedirected, "interactive_execution_required");
            Console.Write("After confirming the original name in pgAdmin, type the approved target ID: ");
            Require(Console.ReadLine() == approvedId.ToString(CultureInfo.InvariantCulture), "interactive_confirmation");

            stage = "approved_service_cases";
            await harness.RunCasesAsync(initial);
            Console.WriteLine("COMPLETE PASS: original name restored; three committed USER_UPDATE audits retained.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"STOP stage={stage} {SafeError(error)}. Inspect state read-only before any recovery. No automatic retry.");
            return 1;
        }
    }

    private static string SafeError(Exception error)
    {
        var chain = new List<Exception>();
        for (Exception? item = error; item is not null && chain.Count < 5; item = item.InnerException)
            chain.Add(item);
        var reason = error is VerificationFailure failure ? failure.Message : "unexpected_exception";
        var sqlState = chain.OfType<PostgresException>().FirstOrDefault()?.SqlState ?? "-";
        var frame = new StackTrace(error, true).GetFrames().FirstOrDefault(f =>
            f.GetMethod()?.DeclaringType?.Assembly == typeof(AdminUserWriteLiveVerification).Assembly);
        var location = frame is null ? "-" :
            $"{Path.GetFileName(frame.GetFileName())}:{frame.GetMethod()?.Name}:{frame.GetFileLineNumber()}";
        return $"reason={reason} exception={chain[0].GetType().Name} inner={string.Join(",", chain.Skip(1).Select(e => e.GetType().Name))} sqlstate={sqlState} location={location}";
    }

    private static DefaultHttpContext CreateRequest(IServiceProvider services, ClaimsPrincipal principal)
    {
        var context = new DefaultHttpContext { RequestServices = services, User = principal };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("localhost", 7090);
        context.Connection.LocalIpAddress = Source;
        context.Connection.RemoteIpAddress = Source;
        context.Request.Headers.Origin = Origin;
        return context;
    }

    private static string ExtractCsrfCookie(HttpContext context)
    {
        var cookies = context.Response.Headers.SetCookie.Where(value =>
            value?.StartsWith(AdminSessionAntiforgery.CookieName + "=", StringComparison.Ordinal) == true).ToArray();
        Require(cookies.Length == 1, "csrf_cookie_count");
        return cookies[0]!.Split(';', 2)[0];
    }

    // Explicit offline mode runs before any configuration or database connection.
    private static async Task<int> RunOfflineAsync()
    {
        try
        {
            using var csrf = new AdminSessionAntiforgery(new AuthProtection(new EphemeralDataProtectionProvider()));
            using var tag = new AdminUserEntityTag();
            var sessions = new AuthSessionStore();
            var account = new EmailOtpAccount(42, "413570438", true, "fixture@example.invalid",
                DateTime.UnixEpoch, "SYSTEM_ADMIN", null, null, 1);
            var auth = new AuthService((_, _) => Task.FromResult<AuthService.AccountCredentials?>(null),
                Environment, NullLogger<AuthService>.Instance, (id, _) =>
                    Task.FromResult<AuthService.AccountRoles?>(new(id, account.Username, true, "SYSTEM_ADMIN", false, null, 1)), sessions);
            var options = new EmailOtpOptions();
            using var challenges = new EmailOtpChallengeStore(TimeProvider.System, options);
            var sender = new TestOtpSender();
            var otp = new EmailOtpService((_, _) => Task.FromResult<EmailOtpAccount?>(account),
                challenges, sender, TimeProvider.System, options, sessions);
            var challenge = await otp.CreateAsync(new VerifiedAccount(account.Id, account.Username, ["SYSTEM_ADMIN"]), Source);
            var proof = await otp.VerifyAsync(challenge.ChallengeId!, Source, sender.Code);
            var session = sessions.TryCreateSession(await auth.CompleteOtpAsync(otp, proof.Proof, default));
            Require(session is not null, "offline_session");
            var actor = AuthRegistration.CreatePrincipal(session!);
            using var services = new ServiceCollection()
                .AddSingleton<IAuthenticationService>(new FixtureAuthentication(actor)).BuildServiceProvider();

            var missingLocal = CreateRequest(services, actor);
            missingLocal.Connection.LocalIpAddress = null;
            var rejected = false;
            try { csrf.Issue(missingLocal); }
            catch (InvalidOperationException) { rejected = true; }
            Require(rejected, "missing_local_ip_reproduction");
            Console.WriteLine("OFFLINE PASS missing local IP reproduces Issue rejection");

            var issue = CreateRequest(services, actor);
            var token = csrf.Issue(issue);
            var cookie = ExtractCsrfCookie(issue);
            Carry(issue, cookie, token);
            rejected = false;
            try { await csrf.ValidateAsync(issue); }
            catch (ArgumentNullException error) when (error.ParamName == "cookieToken") { rejected = true; }
            Require(rejected, "same_context_cookie_reproduction");
            Console.WriteLine("OFFLINE PASS same-context cookie error reproduced");

            static void Carry(HttpContext context, string? cookie, string? token)
            {
                if (cookie is not null)
                    context.Request.Headers.Cookie = cookie;
                if (token is not null)
                    context.Request.Headers[AdminSessionAntiforgery.HeaderName] = token;
            }

            var separate = CreateRequest(services, actor);
            Carry(separate, cookie, token);
            Require(await csrf.ValidateAsync(separate), "split_context_csrf");
            Console.WriteLine("OFFLINE PASS dual loopback and separate-context CSRF");

            foreach (var (label, sentCookie, sentToken) in new[]
            {
                ("missing_cookie", (string?)null, token),
                ("missing_token", cookie, (string?)null),
                ("wrong_token", cookie, "invalid")
            })
            {
                var context = CreateRequest(services, actor);
                Carry(context, sentCookie, sentToken);
                Require(!await csrf.ValidateAsync(context), label);
                Console.WriteLine($"OFFLINE PASS {label}");
            }

            foreach (var (label, mutate) in new (string, Action<DefaultHttpContext>)[]
            {
                ("non_loopback_remote", c => c.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1")),
                ("non_loopback_local", c => c.Connection.LocalIpAddress = IPAddress.Parse("192.0.2.1")),
                ("invalid_https", c => c.Request.Scheme = "http"),
                ("invalid_host", c => c.Request.Host = new HostString("example.invalid", 7090)),
                ("invalid_origin", c => c.Request.Headers.Origin = "https://localhost:7091")
            })
            {
                var context = CreateRequest(services, actor);
                Carry(context, cookie, token);
                mutate(context);
                Require(!await csrf.ValidateAsync(context), label);
                Console.WriteLine($"OFFLINE PASS {label}");
            }

            await using var db = new ImagingAiDbContext(new DbContextOptionsBuilder<ImagingAiDbContext>()
                .UseNpgsql("Host=127.0.0.1;Port=1;Database=disabled;Username=disabled").Options);
            var writer = new AdminUserWriteService(db, auth, sessions, csrf, tag, Json,
                NullLogger<AdminUserWriteService>.Instance);

            async Task<int> VerifyPrincipal(ClaimsPrincipal principal)
            {
                using var requestServices = new ServiceCollection()
                    .AddSingleton<IAuthenticationService>(new FixtureAuthentication(principal)).BuildServiceProvider();
                var context = CreateRequest(requestServices, principal);
                Carry(context, cookie, token);
                return (await writer.UpdateDisplayNameAsync(context, FixedTargetId, new("offline fixture"))).Status;
            }

            var reviewer = new ClaimsPrincipal(new ClaimsIdentity(actor.Claims
                .Where(claim => claim.Type != ClaimTypes.Role).Append(new Claim(ClaimTypes.Role, "MEDICAL_REVIEWER")),
                AuthRegistration.Scheme));
            Require(await VerifyPrincipal(reviewer) == 403, "reviewer_rejected");
            Require(await VerifyPrincipal(new ClaimsPrincipal(new ClaimsIdentity())) == 403, "invalid_principal_rejected");
            sessions.RevokeSession(session!.Id);
            Require(await VerifyPrincipal(actor) == 401, "revoked_session_rejected");
            Console.WriteLine("OFFLINE PASS invalid, reviewer and revoked Session rejected before database access");

            var diagnostic = SafeError(new InvalidOperationException("fixture-secret-not-for-output",
                new ArgumentException("fixture-secret-not-for-output")));
            Require(!diagnostic.Contains("fixture-secret-not-for-output", StringComparison.Ordinal) &&
                diagnostic.Contains("inner=ArgumentException", StringComparison.Ordinal), "diagnostic_redaction");
            Console.WriteLine($"OFFLINE PASS redacted diagnostic: {diagnostic}");

            var first = new RequestTrace { Label = "offline-D1" };
            var second = new RequestTrace { Label = "offline-D2" };
            var uncertain = new RequestTrace { Label = "offline-unknown" };
            Require(first.State == "not_started" && second.State == "not_started", "initial_transaction_state");
            var firstTx = Guid.NewGuid();
            var secondTx = Guid.NewGuid();
            first.Started(firstTx);
            second.Started(secondTx);
            first.Committing();
            first.Committed();
            second.RolledBack();
            uncertain.Started(Guid.NewGuid());
            uncertain.Committing();
            uncertain.ServiceResult(new(503, OperationId: Guid.NewGuid(), CommitUnknown: true));
            Require(first.State == "committed_confirmed" && first.TransactionId == firstTx &&
                second.State == "rollback_confirmed" && second.TransactionId == secondTx &&
                uncertain.State == "commit_unknown", "isolated_transaction_states");
            var disposedOnly = new RequestTrace { Label = "offline-no-terminal-callback" };
            disposedOnly.Started(Guid.NewGuid());
            disposedOnly.ServiceResult(new(503));
            Require(disposedOnly.State == "started_terminal_callback_not_observed", "unobserved_rollback");
            Console.WriteLine("OFFLINE PASS transaction-state simulation and per-request isolation");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("OFFLINE FAIL " + SafeError(error));
            return 1;
        }
    }

    private sealed record Baseline(long Id, string? DisplayName, long Version, string OtherColumnsDigest,
        long ActorId, long AuditCount, string BusinessCounts);

    private sealed class Harness(string connection)
    {
        private readonly AuthSessionStore sessions = new();
        private readonly string marker = "Phase864-" + Guid.NewGuid().ToString("N");

        private ImagingAiDbContext CreateDb(params IInterceptor[] interceptors)
        {
            var options = new DbContextOptionsBuilder<ImagingAiDbContext>().UseNpgsql(connection);
            options.AddInterceptors(interceptors);
            return new(options.Options);
        }

        // All out-of-band observations, including verification from another connection, are read-only.
        private async Task<T> ReadAsync<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> read)
        {
            await using var db = new NpgsqlConnection(connection);
            await db.OpenAsync();
            await using var transaction = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            await using var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", db, transaction);
            await readOnly.ExecuteNonQueryAsync();
            var result = await read(db, transaction);
            await transaction.RollbackAsync();
            return result;
        }

        private static NpgsqlCommand Command(string sql, NpgsqlConnection db, NpgsqlTransaction tx,
            params (string Name, object Value)[] parameters)
        {
            var command = new NpgsqlCommand(sql, db, tx);
            foreach (var (name, value) in parameters)
                command.Parameters.AddWithValue(name, value);
            return command;
        }

        internal Task<Baseline> ReadBaselineAsync() => ReadAsync<Baseline>(async (db, tx) =>
        {
            await using var guard = Command("""
                SELECT current_database()='imaging_ai_db' AND inet_server_port()=5432
                   AND inet_server_addr()='127.0.0.1'::inet AND current_user='imaging_ai_user'
                   AND session_user='imaging_ai_user' AND current_setting('server_version_num')='180006'
                   AND current_setting('transaction_read_only')='on'
                   AND has_function_privilege(current_user,'pg_catalog.pg_advisory_xact_lock(integer,integer)','EXECUTE')
                   AND (SELECT count(*)=17 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                        WHERE n.nspname IN ('clinical','system') AND c.relkind IN ('r','p'))
                   AND (SELECT count(*)=16 AND bool_and(c.relowner='postgres'::regrole
                           AND has_sequence_privilege(current_user,c.oid,'SELECT')
                           AND has_sequence_privilege(current_user,c.oid,'USAGE')
                           AND has_sequence_privilege(current_user,c.oid,'UPDATE'))
                        FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                        WHERE n.nspname IN ('clinical','system') AND c.relkind='S')
                   AND (SELECT count(*)=14 AND bool_and(
                           has_column_privilege(current_user,a.attrelid,a.attnum,'SELECT')
                           AND NOT has_column_privilege(current_user,a.attrelid,a.attnum,'SELECT WITH GRANT OPTION')
                           AND NOT has_column_privilege(current_user,a.attrelid,a.attnum,'INSERT, REFERENCES')
                           AND NOT has_column_privilege(current_user,a.attrelid,a.attnum,'UPDATE WITH GRANT OPTION')
                           AND has_column_privilege(current_user,a.attrelid,a.attnum,'UPDATE')=(a.attname='display_name'))
                        FROM pg_attribute a WHERE a.attrelid='system.user_account'::regclass
                          AND a.attnum>0 AND NOT a.attisdropped)
                   AND (SELECT count(*)=1 FROM pg_attribute a CROSS JOIN LATERAL aclexplode(a.attacl) x
                        WHERE a.attrelid='system.user_account'::regclass AND a.attname='display_name'
                          AND x.grantor='postgres'::regrole AND x.grantee=current_user::regrole
                          AND x.privilege_type='UPDATE' AND NOT x.is_grantable)
                   AND NOT has_table_privilege(current_user,'system.user_account',
                       'SELECT, INSERT, UPDATE, DELETE, REFERENCES, TRIGGER, TRUNCATE, MAINTAIN')
                   AND has_table_privilege(current_user,'system.role','SELECT')
                   AND has_table_privilege(current_user,'system.audit_trail','SELECT')
                   AND has_table_privilege(current_user,'system.audit_trail','INSERT')
                   AND NOT EXISTS (SELECT 1
                       FROM (VALUES ('UPDATE'),('DELETE'),('REFERENCES'),('TRIGGER'),('MAINTAIN')) AS p(privilege)
                       WHERE NOT has_table_privilege(current_user,'system.audit_trail',p.privilege))
                   AND NOT has_table_privilege(current_user,'system.audit_trail','TRUNCATE')
                   AND NOT EXISTS (SELECT 1 FROM pg_class WHERE oid IN
                       ('system.user_account'::regclass,'system.audit_trail'::regclass)
                       AND (relrowsecurity OR relforcerowsecurity))
                   AND NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgrelid IN
                       ('system.user_account'::regclass,'system.audit_trail'::regclass)
                       AND NOT tgisinternal AND tgenabled<>'D')
                   AND NOT EXISTS (SELECT 1 FROM pg_rewrite WHERE ev_class IN
                       ('system.user_account'::regclass,'system.audit_trail'::regclass))
                """, db, tx);
            Require(await guard.ExecuteScalarAsync() is true, "schema_or_acl");

            await using var target = Command("""
                SELECT u.user_id, u.display_name, u.auth_version,
                       encode(sha256(convert_to(jsonb_build_array(u.user_id, u.username,
                           u.password_hash, u.role_id, u.secondary_role_id, u.created_at, u.is_active,
                           u.email, u.email_verified_at, u.last_login_at, u.auth_version,
                           u.development_admitted, u.password_initialized)::text,'UTF8')),'hex')
                FROM system.user_account u JOIN system.role r ON r.role_id=u.role_id
                WHERE u.user_id=@target AND u.username COLLATE pg_catalog."C"=@username AND u.is_active
                  AND r.role_code COLLATE pg_catalog."C"='MEDICAL_REVIEWER'
                  AND u.secondary_role_id IS NULL AND u.auth_version>0
                """, db, tx, ("target", FixedTargetId), ("username", TargetUsername));
            await using var rows = await target.ExecuteReaderAsync();
            Require(await rows.ReadAsync(), "eligible_reviewer_target");
            var id = rows.GetInt64(0);
            var name = rows.IsDBNull(1) ? null : rows.GetString(1);
            var version = rows.GetInt64(2);
            var digest = rows.GetString(3);
            Require(id > 0 && !await rows.ReadAsync(), "unique_target");
            await rows.CloseAsync();

            await using var actorIds = Command("""
                SELECT DISTINCT u.user_id FROM system.user_account u
                JOIN system.role r ON r.role_id IN (u.role_id,u.secondary_role_id)
                WHERE u.is_active AND u.auth_version>0 AND u.email_verified_at IS NOT NULL
                  AND r.role_code COLLATE pg_catalog."C"='SYSTEM_ADMIN'
                """, db, tx);
            await using var actors = await actorIds.ExecuteReaderAsync();
            Require(await actors.ReadAsync(), "eligible_actor_candidate");
            var actorId = actors.GetInt64(0);
            Require(actorId != id && !await actors.ReadAsync(), "unique_actor_candidate");
            await actors.CloseAsync();

            await using var counts = Command("""
                SELECT (SELECT count(*) FROM system.audit_trail), jsonb_build_array(
                    (SELECT count(*) FROM system.user_account),
                    (SELECT count(*) FROM clinical.clinical_report),
                    (SELECT count(*) FROM clinical.patient),
                    (SELECT count(*) FROM system.exception_queue),
                    (SELECT count(*) FROM system.ocr_candidate_batch),
                    (SELECT count(*) FROM system.processing_log),
                    (SELECT count(*) FROM system.review_record),
                    (SELECT jsonb_object_agg(s, n) FROM (
                        SELECT processing_status::text s,count(*) n FROM clinical.clinical_report GROUP BY 1
                    ) AS report_status),
                    (SELECT jsonb_object_agg(s, n) FROM (
                        SELECT status::text s,count(*) n FROM system.exception_queue GROUP BY 1
                    ) AS exception_status))::text
                """, db, tx);
            await using var totals = await counts.ExecuteReaderAsync();
            Require(await totals.ReadAsync(), "baseline_counts");
            return new(id, name, version, digest, actorId, totals.GetInt64(0), totals.GetString(1));
        });

        internal async Task CheckActorAsync(long actorId)
        {
            await using var db = CreateDb();
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
            var binding = await EmailOtpService.ReadAccountAsync(db, actorId, default);
            var auth = new AuthService(db, Environment, NullLogger<AuthService>.Instance, sessions);
            Require(binding is { IsEligible: true } && auth.IsEligible(binding.Username) &&
                (binding.PrimaryRole == "SYSTEM_ADMIN" || binding.SecondaryRole == "SYSTEM_ADMIN"), "actor_login_data");
            await tx.RollbackAsync();
        }

        private async Task<AuthSessionStore.DevelopmentSession> CreateTestSessionAsync(long actorId)
        {
            await using var db = CreateDb();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
            var binding = await EmailOtpService.ReadAccountAsync(db, actorId, default);
            var auth = new AuthService(db, Environment, NullLogger<AuthService>.Instance, sessions);
            Require(binding is { IsEligible: true } && auth.IsEligible(binding.Username), "actor_login_data");
            var account = binding!;
            var roles = account.SecondaryRoleId.HasValue
                ? new[] { account.PrimaryRole!, account.SecondaryRole! } : [account.PrimaryRole!];
            Require(roles.Contains("SYSTEM_ADMIN", StringComparer.Ordinal), "actor_admin_role");
            var options = new EmailOtpOptions();
            var clock = TimeProvider.System;
            using var challenges = new EmailOtpChallengeStore(clock, options);
            var sender = new TestOtpSender();
            var otp = new EmailOtpService((id, ct) => EmailOtpService.ReadAccountAsync(db, id, ct),
                challenges, sender, clock, options, sessions);
            // Issue a separate process-local fixture Session. No real password, Gmail, or browser cookie.
            var pending = await otp.CreateAsync(new VerifiedAccount(actorId, account.Username, roles)
                { AuthVersion = account.AuthVersion }, Source);
            Require(pending is { Status: EmailOtpStatus.Pending, ChallengeId: not null }, "fixture_otp");
            var proof = await otp.VerifyAsync(pending.ChallengeId!, Source, sender.Code);
            var result = await auth.CompleteOtpAsync(otp, proof.Proof, default);
            if (result.Status == RoleConfirmationStatus.RoleSelectionRequired)
                result = await auth.ConfirmSelectedRoleAsync(otp, result.PendingRoleToken, "SYSTEM_ADMIN");
            var session = sessions.TryCreateSession(result);
            Require(session is { ActiveRoleCode: "SYSTEM_ADMIN" }, "fixture_session");
            await transaction.RollbackAsync();
            return session!;
        }

        internal async Task RunCasesAsync(Baseline initial)
        {
            Console.WriteLine("case=setup stage=service_initialization");
            using var tag = new AdminUserEntityTag();
            using var csrf = new AdminSessionAntiforgery(new AuthProtection(new EphemeralDataProtectionProvider()));
            Console.WriteLine("case=setup stage=synthetic_session");
            var actor = await CreateTestSessionAsync(initial.ActorId);
            var revokedActor = await CreateTestSessionAsync(initial.ActorId);
            var firstName = marker + "-A";
            var secondName = marker + "-B";
            Console.WriteLine($"Test names: {firstName}, {secondName}.");

            async Task<string> ReadTag()
            {
                await using var db = CreateDb();
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
                await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
                var detail = await new EfAdminUserReadStore(db).GetAsync(initial.Id, default);
                Require(detail is not null && detail.AuthVersion == initial.Version && !detail.User.IsProtectedServiceAccount,
                    "target_detail");
                var value = AdminUserReadEndpoints.CreateRepresentation(detail!, tag, Json.Value.SerializerOptions).Tag;
                await tx.RollbackAsync();
                return value;
            }

            async Task<AdminUserWriteService.Result> Write(string label, string? name, string etag,
                AuthSessionStore.DevelopmentSession session, CommandProbe probe)
            {
                var trace = probe.Trace;
                trace.Label = label;
                trace.Mark("service_initialization");
                try
                {
                    await using var db = CreateDb(probe, new TransactionProbe(trace));
                    trace.ContextId = db.ContextId.InstanceId;
                    var auth = new AuthService(db, Environment, NullLogger<AuthService>.Instance, sessions);
                    var principal = AuthRegistration.CreatePrincipal(session);
                    await using var services = new ServiceCollection()
                        .AddSingleton<IAuthenticationService>(new FixtureAuthentication(principal)).BuildServiceProvider();
                    var issue = CreateRequest(services, principal);
                    trace.Mark("csrf_issue");
                    var requestToken = csrf.Issue(issue);
                    var cookie = ExtractCsrfCookie(issue);
                    var context = CreateRequest(services, principal);
                    context.Request.Headers.IfMatch = etag;
                    context.Request.Headers.Cookie = cookie;
                    context.Request.Headers[AdminSessionAntiforgery.HeaderName] = requestToken;
                    trace.Mark("csrf_validate");
                    Require(await csrf.ValidateAsync(context), "csrf_validation");
                    var service = new AdminUserWriteService(db, auth, sessions, csrf, tag, Json,
                        NullLogger<AdminUserWriteService>.Instance);
                    trace.Mark("service_invoke");
                    var outcome = await service.UpdateDisplayNameAsync(context, initial.Id, new(name));
                    trace.ServiceResult(outcome);
                    Require(!outcome.CommitUnknown, "commit_unknown");
                    return outcome;
                }
                catch (Exception error)
                {
                    trace.Error(error);
                    throw;
                }
            }

            async Task Confirm(string label, string? expectedName, int audits)
            {
                Console.WriteLine($"case={label} stage=external_readonly_check");
                var observed = await ReadBaselineAsync();
                Require(observed == initial with { DisplayName = expectedName, AuditCount = initial.AuditCount + audits },
                    "after_state_or_business_counts");
            }

            async Task ConfirmAudit(AdminUserWriteService.Result outcome)
            {
                Require(outcome.Status == 204 && outcome.OperationId.HasValue, "committed_update");
                var snapshot = AdminUserAuditWriter.DisplayNameSnapshot(initial.Id, outcome.OperationId!.Value);
                var total = await ReadAsync(async (db, tx) =>
                {
                    await using var command = Command("""
                        SELECT count(*) FROM system.audit_trail WHERE actor_id=@actor
                          AND report_id IS NULL AND action='USER_UPDATE' AND data_version=1
                          AND before_json=@snapshot AND after_json=@snapshot
                        """, db, tx, ("actor", initial.ActorId), ("snapshot", snapshot));
                    return await command.ExecuteScalarAsync();
                });
                Require(total is 1L, "operation_audit");
            }

            await Confirm("A", initial.DisplayName, 0);
            var originalTag = await ReadTag();
            await ConfirmAudit(await Write("A", firstName, originalTag, actor, new()));
            await Confirm("A", firstName, 1);
            Console.WriteLine("PASS name update, unchanged version and matching audit");

            var firstTag = await ReadTag();
            var noOp = new CommandProbe { RejectUpdate = true };
            var same = await Write("B", " " + firstName + " ", firstTag, actor, noOp);
            Require(same.Status == 204 && same.OperationId is null && noOp.Updates == 0 && noOp.Audits == 0, "no_op");
            await Confirm("B", firstName, 1);
            Console.WriteLine("PASS normalized no-op performed no update or audit");

            var fault = new CommandProbe { BeforeAudit = () => throw new InvalidOperationException("Injected audit failure.") };
            Require((await Write("C", marker + "-ROLLBACK", firstTag, actor, fault)).Status == 503 &&
                fault.Updates == 1 && fault.Audits == 1, "injected_audit_failure");
            await Confirm("C", firstName, 1);
            Console.WriteLine("PASS interceptor-induced rollback observed from a separate connection");

            var firstAtAudit = Signal();
            var releaseFirst = Signal();
            var secondPid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var first = Write("D1", secondName, firstTag, actor, new CommandProbe
            {
                BeforeAudit = async () =>
                {
                    firstAtAudit.TrySetResult();
                    await releaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(4));
                }
            });
            Task<AdminUserWriteService.Result>? second = null;
            try
            {
                await firstAtAudit.Task.WaitAsync(TimeSpan.FromSeconds(6));
                second = Write("D2", marker + "-STALE", firstTag, actor, new CommandProbe
                {
                    RejectUpdate = true,
                    BeforeAdvisoryLock = pid => secondPid.TrySetResult(pid)
                });
                await ObserveAdvisoryWaitAsync(await secondPid.Task.WaitAsync(TimeSpan.FromSeconds(2)));
            }
            finally
            {
                releaseFirst.TrySetResult();
                if (second is null)
                    await first;
                else
                    await Task.WhenAll(first, second);
            }
            await ConfirmAudit(await first);
            Require(second is not null && (await second).Status == 412, "concurrent_stale_etag");
            Require((await Write("D-old", marker + "-OLD", originalTag, actor,
                new CommandProbe { RejectUpdate = true })).Status == 412, "old_etag");
            await Confirm("D", secondName, 2);
            Console.WriteLine("PASS observed advisory wait, one concurrent commit and stale ETag rejection");

            var beforeRevoke = await ReadTag();
            var revoke = new CommandProbe
            {
                RejectUpdate = true,
                BeforeAdvisoryLock = _ => sessions.RevokeSession(revokedActor.Id)
            };
            Require((await Write("E", marker + "-REVOKED", beforeRevoke, revokedActor, revoke)).Status == 401 &&
                revoke.Updates == 0 && revoke.Audits == 0, "transaction_actor_revocation");
            await Confirm("E", secondName, 2);
            Console.WriteLine("PASS revoked process-local actor rejected inside transaction");

            // Restore only at the verified final checkpoint. An uncertain or unexpected result stops the run.
            await ConfirmAudit(await Write("F", initial.DisplayName, beforeRevoke, actor, new()));
            await Confirm("F", initial.DisplayName, 3);
        }

        private async Task ObserveAdvisoryWaitAsync(int pid)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var waiting = await ReadAsync(async (db, tx) =>
                {
                    await using var command = Command("""
                        SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_locks
                            WHERE pid=@pid AND locktype='advisory' AND NOT granted
                              AND classid=854 AND objid=863 AND objsubid=2)
                        """, db, tx, ("pid", pid));
                    return await command.ExecuteScalarAsync(timeout.Token) is true;
                });
                if (waiting)
                    return;
                await Task.Delay(25, timeout.Token);
            }
        }
    }

    private sealed class CommandProbe : DbCommandInterceptor
    {
        internal RequestTrace Trace { get; } = new();
        internal Func<Task>? BeforeAudit { get; init; }
        internal Action<int>? BeforeAdvisoryLock { get; init; }
        internal bool RejectUpdate { get; init; }
        internal int Updates { get; private set; }
        internal int Audits { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock(854, 863)", StringComparison.Ordinal))
            {
                Trace.Mark("advisory_lock");
                BeforeAdvisoryLock?.Invoke(((NpgsqlConnection)command.Connection!).ProcessID);
            }
            if (command.CommandText.Contains("FOR NO KEY UPDATE", StringComparison.OrdinalIgnoreCase))
                Trace.Mark("for_no_key_update");
            if (command.CommandText.TrimStart().StartsWith("UPDATE system.user_account ", StringComparison.OrdinalIgnoreCase))
            {
                Trace.Mark("update");
                Updates++;
                if (RejectUpdate)
                    throw new InvalidOperationException("Unexpected update in a rejection case.");
            }
            if (command.CommandText.TrimStart().StartsWith("INSERT INTO system.audit_trail", StringComparison.OrdinalIgnoreCase))
            {
                Trace.Mark("audit_insert");
                Audits++;
                if (BeforeAudit is not null)
                {
                    try { await BeforeAudit(); }
                    catch (Exception error)
                    {
                        Trace.Error(error);
                        throw;
                    }
                }
            }
            return result;
        }

        public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData,
            CancellationToken cancellationToken = default)
        {
            Trace.Error(eventData.Exception);
            return Task.CompletedTask;
        }
    }

    private sealed class RequestTrace
    {
        private readonly Guid requestId = Guid.NewGuid();
        internal string Label { get; set; } = "setup";
        internal Guid? ContextId { get; set; }
        internal Guid? TransactionId { get; private set; }
        internal string State { get; private set; } = "not_started";
        private string stage = "initialization";

        internal void Mark(string name)
        {
            stage = name;
            Console.WriteLine(Prefix());
        }

        internal void Started(Guid id)
        {
            TransactionId = id;
            State = "started";
            Mark("transaction_started");
        }

        internal void Committing()
        {
            State = "commit_pending";
            Mark("commit");
        }

        internal void Committed()
        {
            State = "committed_confirmed";
            Mark("commit_confirmed");
        }

        internal void RolledBack()
        {
            State = "rollback_confirmed";
            Mark("rollback_confirmed");
        }

        internal void ServiceResult(AdminUserWriteService.Result result)
        {
            if (State == "commit_pending" || (result.CommitUnknown && State != "committed_confirmed"))
                State = "commit_unknown";
            if (State == "started")
                State = "started_terminal_callback_not_observed";
            Console.WriteLine($"{Prefix()} status={result.Status} operation_id={result.OperationId} commit_unknown={result.CommitUnknown}");
        }

        internal void Error(Exception error) => Console.Error.WriteLine($"{Prefix()} {SafeError(error)}");

        private string Prefix() =>
            $"case={Label} stage={stage} request={requestId} context={ContextId} tx={TransactionId} state={State}";
    }

    private sealed class TransactionProbe(RequestTrace trace) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            trace.Mark("transaction_begin");
            return ValueTask.FromResult(result);
        }

        public override ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection,
            TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            trace.Started(eventData.TransactionId);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            trace.Committing();
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            trace.Committed();
            return Task.CompletedTask;
        }

        public override ValueTask<InterceptionResult> TransactionRollingBackAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            trace.Mark("rollback");
            return ValueTask.FromResult(result);
        }

        public override Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            trace.RolledBack();
            return Task.CompletedTask;
        }

        public override Task TransactionFailedAsync(DbTransaction transaction, TransactionErrorEventData eventData,
            CancellationToken cancellationToken = default)
        {
            trace.Error(eventData.Exception);
            return Task.CompletedTask;
        }
    }

    private sealed class FixtureAuthentication(System.Security.Claims.ClaimsPrincipal principal) : IAuthenticationService
    {
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) =>
            Task.FromResult(scheme == AuthRegistration.Scheme
                ? AuthenticateResult.Success(new AuthenticationTicket(principal, scheme))
                : AuthenticateResult.NoResult());
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();
        public Task SignInAsync(HttpContext context, string? scheme, System.Security.Claims.ClaimsPrincipal user,
            AuthenticationProperties? properties) => throw new NotSupportedException();
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => throw new NotSupportedException();
    }

    private sealed class DevelopmentEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class VerificationFailure(string reason) : Exception(reason);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Require(bool condition, string reason)
    {
        if (!condition)
            throw new VerificationFailure(reason);
    }
}
