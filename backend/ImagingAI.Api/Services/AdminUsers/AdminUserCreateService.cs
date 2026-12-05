using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using ImagingAI.Api.Contracts.AdminUsers;
using ImagingAI.Api.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace ImagingAI.Api.Services.AdminUsers;

internal sealed class AdminUserCreateService(ImagingAiDbContext database, AuthService auth,
    AuthSessionStore sessions, AdminUserStepUpStore stepUp, AdminUserWriteEndpoints.CreateIntents intents,
    IConfiguration configuration)
{
    private static readonly PasswordHasher<object> Hasher = new();
    internal sealed record Intent(string Username, string? DisplayName, string Email,
        string PrimaryRoleCode, string? SecondaryRoleCode)
    {
        internal bool IncludesAdministrator => PrimaryRoleCode == "SYSTEM_ADMIN" || SecondaryRoleCode == "SYSTEM_ADMIN";
        internal string Digest => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
    }

    internal static Intent? Normalize(CreateAdminUserRequest? request)
    {
        if (request is null || !AdminUserContractValidation.IsValid(request) ||
            request.Email?.Trim() is not { } email || !AdminUserContractValidation.IsEmailValid(email) ||
            string.Equals(request.Username, "dev_uploader", StringComparison.OrdinalIgnoreCase))
            return null;
        AdminUserContractValidation.TryNormalizeDisplayName(request.DisplayName, out var name);
        return new(request.Username!.ToLowerInvariant(), name, email, request.PrimaryRoleCode!, request.SecondaryRoleCode);
    }

    internal async Task<(AdminUserDetailResult? Detail, int Status, Guid? UnknownOperation)> CreateAsync(
        AuthSessionStore.DevelopmentSession session, Intent intent,
        AdminUserWriteEndpoints.CreateIntents.Entry authorizedEntry, CancellationToken token)
    {
        var operationId = Guid.NewGuid();
        var committing = false;
        try
        {
            await using var transaction = await database.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
            await database.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '5s'", token);
            await database.Database.ExecuteSqlRawAsync("SELECT pg_catalog.pg_advisory_xact_lock(854, 863)", token);
            await database.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT user_id FROM system.user_account WHERE user_id={session.UserId} FOR NO KEY UPDATE
                """, token);
            var actor = await EmailOtpService.ReadAccountAsync(database, session.UserId, token);
            if (actor is not { IsEligible: true } || actor != session.OtpBinding ||
                await auth.RevalidateSessionAsync(session, token) != Models.RoleConfirmationStatus.RoleConfirmed ||
                session.ActiveRoleCode != "SYSTEM_ADMIN" ||
                !ReferenceEquals(sessions.FindSession(session.Id), session))
                return (null, 401, null);

            if (intent.IncludesAdministrator && !configuration.GetValue<bool>("AdminUsers:EnableAdministratorChanges"))
                return (null, 403, null);

            var proof = intents.Take(session.Id, authorizedEntry);
            var checkedProof = await stepUp.ConsumeAsync(session, "USER_CREATE", 0, intent.Digest, proof, token);
            if (checkedProof != EmailOtpStatus.Verified)
                return (null, checkedProof == EmailOtpStatus.Unavailable ? 503 : 403, null);

            var hash = Hasher.HashPassword(new object(), Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
            await using var command = database.Database.GetDbConnection().CreateCommand();
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = """
                INSERT INTO system.user_account (username, display_name, password_hash, role_id, secondary_role_id, is_active, email)
                SELECT @username, @name, @hash, primary_role.role_id, secondary_role.role_id, FALSE, @email
                FROM system.role AS primary_role
                LEFT JOIN system.role AS secondary_role ON secondary_role.role_code = @secondary
                WHERE primary_role.role_code = @primary
                  AND (@secondary IS NULL OR secondary_role.role_id IS NOT NULL)
                RETURNING user_id
                """;
            command.Parameters.Add(new NpgsqlParameter("username", NpgsqlTypes.NpgsqlDbType.Varchar) { Value = intent.Username });
            command.Parameters.Add(new NpgsqlParameter("name", NpgsqlTypes.NpgsqlDbType.Varchar) { Value = (object?)intent.DisplayName ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("hash", NpgsqlTypes.NpgsqlDbType.Text) { Value = hash });
            command.Parameters.Add(new NpgsqlParameter("email", NpgsqlTypes.NpgsqlDbType.Varchar) { Value = intent.Email });
            command.Parameters.Add(new NpgsqlParameter("primary", NpgsqlTypes.NpgsqlDbType.Varchar) { Value = intent.PrimaryRoleCode });
            command.Parameters.Add(new NpgsqlParameter("secondary", NpgsqlTypes.NpgsqlDbType.Varchar) { Value = (object?)intent.SecondaryRoleCode ?? DBNull.Value });
            if (await command.ExecuteScalarAsync(token) is not long id)
                return (null, 503, null);

            await new AdminUserAuditWriter(database).AppendCreateAsync(session.UserId, id, operationId,
                intent.PrimaryRoleCode, intent.SecondaryRoleCode, token);
            var detail = await new EfAdminUserReadStore(database).GetAsync(id, token);
            if (detail is null)
                return (null, 503, null);
            if (!ReferenceEquals(sessions.FindSession(session.Id), session))
                return (null, 401, null);
            committing = true;
            await transaction.CommitAsync(token);
            return (detail, 201, null);
        }
        catch (PostgresException error) when (!committing && error.SqlState == "23505" &&
            error.ConstraintName is "user_account_username_key" or "ux_user_account_username_normalized" or "ux_user_account_email_normalized")
        {
            return (null, 409, null);
        }
        catch (Exception error) when (committing || error is System.Data.Common.DbException or InvalidOperationException or TimeoutException)
        {
            return (null, 503, committing ? operationId : null);
        }
    }

}
