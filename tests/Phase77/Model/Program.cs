using ImagingAI.Api.Data;
using ImagingAI.Api.Models.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
static void Check(bool pass, string item) { if (!pass) throw new Exception(item); Console.WriteLine("PASS " + item); }
using var db = new ImagingAiDbContext(new DbContextOptionsBuilder<ImagingAiDbContext>()
    .UseNpgsql("Host=127.0.0.1;Port=1;Database=offline;Username=offline").Options);
var entity = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(UserAccount))!;
var email = entity.FindProperty(nameof(UserAccount.Email))!;
var verified = entity.FindProperty(nameof(UserAccount.EmailVerifiedAt))!;
Check(email.IsNullable && email.GetColumnName() == "email" && email.GetColumnType() == "character varying(254)" && email.GetMaxLength() == 254, "nullable varchar(254) email mapping");
Check(verified.ClrType == typeof(DateTime?) && verified.IsNullable && verified.GetColumnName() == "email_verified_at" && verified.GetColumnType() == "timestamp with time zone", "nullable timestamptz mapping");
Check(entity.GetCheckConstraints().Any(c => c.Name == "ck_user_account_email_nonblank" && c.Sql == "email IS NULL OR (length(email) > 0 AND email !~ '[[:space:][:cntrl:]]')") &&
entity.GetCheckConstraints().Any(c => c.Name == "ck_user_account_email_verified_requires_email" && c.Sql == "email_verified_at IS NULL OR email IS NOT NULL") &&
entity.GetCheckConstraints().Any(c => c.Name == "ck_user_account_distinct_roles"), "three CHECK mappings");
Check(entity.FindPrimaryKey()!.Properties.Single().Name == "UserId" &&
entity.GetForeignKeys().Select(f => f.GetConstraintName()).Order().SequenceEqual(new[]{"fk_user_role","fk_user_secondary_role"}), "original PK and role relationships");
Check(!entity.GetIndexes().Any(i => i.Properties.Contains(email)), "no ordinary Email index");
var newAccount = new UserAccount();
Check(newAccount.DisplayName is null && newAccount.LastLoginAt is null && newAccount.AuthVersion == 1L &&
      !newAccount.DevelopmentAdmitted && !newAccount.PasswordInitialized, "Phase 8 CLR defaults");
foreach (var (property, column, type, clrType, nullable, defaultValue) in
    new (string, string, string, Type, bool, object?)[]
    {
        (nameof(UserAccount.DisplayName), "display_name", "character varying(100)", typeof(string), true, null),
        (nameof(UserAccount.LastLoginAt), "last_login_at", "timestamp with time zone", typeof(DateTime?), true, null),
        (nameof(UserAccount.AuthVersion), "auth_version", "bigint", typeof(long), false, 1L),
        (nameof(UserAccount.DevelopmentAdmitted), "development_admitted", "boolean", typeof(bool), false, false),
        (nameof(UserAccount.PasswordInitialized), "password_initialized", "boolean", typeof(bool), false, false)
    })
{
    var mapped = entity.FindProperty(property)!;
    Check(mapped.GetColumnName() == column && mapped.GetColumnType() == type &&
          mapped.ClrType == clrType && mapped.IsNullable == nullable &&
          Equals(mapped.GetDefaultValue(), defaultValue), $"Phase 8 mapping: {column}");
}
Check(entity.FindProperty(nameof(UserAccount.DisplayName))!.GetMaxLength() == 100, "display name length");
var utc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
var lastLogin = entity.FindProperty(nameof(UserAccount.LastLoginAt))!;
Check(lastLogin.GetRelationalTypeMapping().GenerateSqlLiteral(utc).Contains("TIMESTAMPTZ", StringComparison.Ordinal),
      "UTC value uses a timestamptz SQL literal");
Check(entity.GetCheckConstraints().Any(c => c.Name == "ck_user_account_auth_version_positive" &&
                                            c.Sql == "auth_version > 0"), "positive version CHECK");
var usernameIndexes = entity.GetIndexes().Where(i => i.Properties.Any(p => p.Name == nameof(UserAccount.Username))).ToArray();
Check(usernameIndexes.Length == 1 && usernameIndexes[0].IsUnique &&
      usernameIndexes[0].GetDatabaseName() == "user_account_username_key", "only original Username index mapped in EF");

var query = db.UserAccounts.Include(x => x.Role).Include(x => x.SecondaryRole).ToQueryString();
Check(query.Contains("email_verified_at") && query.Contains("auth_version") && query.Contains("LEFT JOIN"), "full entity projection and optional role join");
Check(db.Database.GetDbConnection().State == System.Data.ConnectionState.Closed, "connection never opened");
