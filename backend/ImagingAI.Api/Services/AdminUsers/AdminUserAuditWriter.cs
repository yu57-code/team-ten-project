using System.Text.Json;
using ImagingAI.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace ImagingAI.Api.Services.AdminUsers;

internal sealed class AdminUserAuditWriter(ImagingAiDbContext database)
{
    internal static string DisplayNameSnapshot(long targetUserId, Guid operationId) =>
        JsonSerializer.Serialize(new { targetUserId, operationId, field = "display_name" });

    internal async Task AppendSecurityChangeAsync(long actorId, long targetUserId, Guid operationId,
        string action, bool roleChanged, bool emailChanged, bool active, CancellationToken token)
    {
        if (database.Database.CurrentTransaction is null)
            throw new InvalidOperationException("An account write transaction is required.");
        var snapshot = JsonSerializer.Serialize(new { targetUserId, operationId, roleChanged, emailChanged, isActive = active });
        if (await database.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO system.audit_trail (actor_id, report_id, action, action_at, after_json, data_version)
            VALUES ({actorId}, NULL, {action}, pg_catalog.timezone('UTC', CURRENT_TIMESTAMP), {snapshot}, 1)
            """, token) != 1)
            throw new InvalidOperationException("Expected one account audit record.");
    }

    internal async Task AppendCreateAsync(long actorId, long targetUserId, Guid operationId,
        string primaryRoleCode, string? secondaryRoleCode, CancellationToken token)
    {
        if (database.Database.CurrentTransaction is null)
            throw new InvalidOperationException("An account write transaction is required.");
        var snapshot = JsonSerializer.Serialize(new { targetUserId, operationId, primaryRoleCode, secondaryRoleCode,
            isActive = false, passwordInitialized = false, developmentAdmitted = false,
            emailBound = true, emailVerified = false });
        var written = await database.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO system.audit_trail (actor_id, report_id, action, action_at, after_json, data_version)
            VALUES ({actorId}, NULL, 'USER_CREATE', pg_catalog.timezone('UTC', CURRENT_TIMESTAMP), {snapshot}, 1)
            """, token);
        if (written != 1)
            throw new InvalidOperationException("Expected one account audit record.");
    }

    internal async Task AppendDisplayNameChangeAsync(long actorId, long targetUserId, Guid operationId,
        CancellationToken cancellationToken)
    {
        if (database.Database.CurrentTransaction is null)
            throw new InvalidOperationException("An account write transaction is required.");

        // Record the changed field instead of copying user-supplied text into the audit trail.
        var snapshot = DisplayNameSnapshot(targetUserId, operationId);
        var written = await database.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO system.audit_trail
                (actor_id, report_id, action, action_at, before_json, after_json, data_version)
            VALUES ({actorId}, NULL, 'USER_UPDATE', pg_catalog.timezone('UTC', CURRENT_TIMESTAMP),
                {snapshot}, {snapshot}, 1)
            """, cancellationToken);
        if (written != 1)
            throw new InvalidOperationException("Expected one account audit record.");
    }
}
