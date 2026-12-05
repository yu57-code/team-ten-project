using System.Text.Json;
using ImagingAI.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace ImagingAI.Api.Services;

internal sealed class LoginActivityWriter(ImagingAiDbContext database)
{
    internal const string EnableKey = "AdminUsers:EnableLoginTracking";

    internal async Task<bool> RecordAsync(AuthSessionStore.DevelopmentSession session, CancellationToken token)
    {
        await using var transaction = await database.Database.BeginTransactionAsync(token);
        await database.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '5s'", token);
        var changed = await database.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE system.user_account
            SET last_login_at = GREATEST(last_login_at, CURRENT_TIMESTAMP)
            WHERE user_id = {session.UserId}
              AND auth_version = {session.OtpBinding.AuthVersion}
              AND is_active AND email_verified_at = {session.OtpBinding.VerifiedAt}
              AND email = {session.OtpBinding.Email}
            """, token);
        if (changed != 1)
            return false;

        var detail = JsonSerializer.Serialize(new { targetUserId = session.UserId, activeRole = session.ActiveRoleCode });
        var audited = await database.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO system.audit_trail (actor_id, report_id, action, action_at, after_json, data_version)
            VALUES ({session.UserId}, NULL, 'LOGIN_SUCCESS', pg_catalog.timezone('UTC', CURRENT_TIMESTAMP), {detail}, 1)
            """, token);
        if (audited != 1)
            throw new InvalidOperationException("Expected one login audit record.");
        await transaction.CommitAsync(token);
        return true;
    }
}
