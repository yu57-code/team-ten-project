using System.Text.Json;
using ImagingAI.Api.Contracts.AdminUsers;
using ImagingAI.Api.Services.AdminUsers;
using Microsoft.Extensions.Logging.Abstractions;

internal static class AdminUserWriteTests
{
    internal static void Register(Action<string, Func<Task>> register)
    {
        Add("version_bounds", () =>
        {
            Check(AdminUserWriteService.TryAdvanceVersion(1, out var next) && next == 2);
            Check(AdminUserWriteService.TryAdvanceVersion(long.MaxValue - 1, out next) && next == long.MaxValue);
            Check(!AdminUserWriteService.TryAdvanceVersion(long.MaxValue, out next) && next == 0);
            Check(!AdminUserWriteService.TryAdvanceVersion(0, out _));
            Check(!AdminUserWriteService.TryAdvanceVersion(-1, out _));
        });
        Add("security_guard", () =>
        {
            Check(!AdminUserWriteService.CanChangeSecurity(1, 1, false, true, false, true, false, 1));
            Check(!AdminUserWriteService.CanChangeSecurity(1, 1, false, false, true, true, false, 1));
            Check(!AdminUserWriteService.CanChangeSecurity(1, 2, true, false, false, false, false, 1));
            Check(!AdminUserWriteService.CanChangeSecurity(1, 2, false, false, false, true, false, 0));
            Check(AdminUserWriteService.CanChangeSecurity(1, 2, false, false, false, true, false, 1));
            Check(AdminUserWriteService.CanChangeSecurity(1, 2, false, false, false, true, true, 0));
            // A sole administrator can manage a reviewer or preserve their own eligibility.
            Check(AdminUserWriteService.CanChangeSecurity(1, 2, false, false, false, false, false, 0));
            Check(AdminUserWriteService.CanChangeSecurity(1, 1, false, false, false, true, true, 0));
            // Changing the sole administrator's Email or resetting MFA clears their verification.
            Check(!AdminUserWriteService.CanChangeSecurity(1, 1, false, false, false, true, false, 0));
            Check(AdminUserWriteService.CanChangeSecurity(1, 1, false, false, false, true, false, 1));
        });
        Add("audit_allowlist", () =>
        {
            var id = Guid.NewGuid();
            using var document = JsonDocument.Parse(AdminUserAuditWriter.DisplayNameSnapshot(7, id));
            var snapshot = document.RootElement;
            Check(snapshot.EnumerateObject().Select(property => property.Name)
                .ToHashSet(StringComparer.Ordinal).SetEquals(["targetUserId", "operationId", "field"]));
            Check(snapshot.GetProperty("targetUserId").GetInt64() == 7);
            Check(snapshot.GetProperty("operationId").GetGuid() == id);
            Check(snapshot.GetProperty("field").GetString() == "display_name");
        });
        Add("precondition_contract", () =>
        {
            Check(AdminUserContractValidation.ValidateIfMatch(null)?.Status == 428);
            Check(AdminUserContractValidation.ValidateIfMatch("W/\"tag\"")?.Status == 400);
            Check(AdminUserContractValidation.ValidateIfMatch("\"one\", \"two\"")?.Status == 400);
            Check(AdminUserContractValidation.ValidateIfMatch("\"tag\"") is null);
            Check(AdminUserProblem.Create(AdminUserError.StaleVersion).Status == 412);
        });
        Add("security_intent_validation_and_binding", () =>
        {
            var edit = new AdminUserSecurityChange("USER_EDIT", " Alice ", "MEDICAL_REVIEWER",
                "SYSTEM_ADMIN", " alice@example.invalid ", null);
            var normalized = edit.Normalize()!;
            Check(normalized.DisplayName == "Alice" && normalized.Email == "alice@example.invalid");
            Check((edit with { SecondaryRoleCode = "MEDICAL_REVIEWER" }).Normalize() is null);
            Check((edit with { Email = "invalid" }).Normalize() is null);
            Check((edit with { IsActive = false }).Normalize() is null);
            Check((edit with { Operation = "USER_RESET_MFA" }).Normalize() is null);
            var digest = normalized.Digest(7, "\"etag\"");
            Check(digest == normalized.Digest(7, "\"etag\""));
            Check(digest != normalized.Digest(8, "\"etag\""));
            Check(digest != normalized.Digest(7, "\"new\""));
            Check(digest != (normalized with { SecondaryRoleCode = null }).Digest(7, "\"etag\""));
            Check(digest != (normalized with { Email = "another@example.invalid" }).Digest(7, "\"etag\""));
        });
        register("Phase863_commit_gates_credential_cleanup", CommitGatesCleanup);

        void Add(string name, Action test) => register("Phase863_" + name, () =>
        {
            test();
            return Task.CompletedTask;
        });
    }

    private static async Task CommitGatesCleanup()
    {
        var calls = 0;
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = AdminUserWriteService.CommitThenCleanupAsync(() => committed.Task,
            () => Interlocked.Increment(ref calls), NullLogger.Instance, Guid.NewGuid());
        Check(calls == 0);
        committed.SetResult();
        await pending;
        Check(calls == 1);

        try
        {
            await AdminUserWriteService.CommitThenCleanupAsync(() => Task.FromException(new TimeoutException()),
                () => Interlocked.Increment(ref calls), NullLogger.Instance, Guid.NewGuid());
            Check(false);
        }
        catch (TimeoutException)
        {
            Check(calls == 1);
        }

        await AdminUserWriteService.CommitThenCleanupAsync(() => Task.CompletedTask,
            () => throw new InvalidOperationException(), NullLogger.Instance, Guid.NewGuid());
    }

    private static void Check(bool condition)
    {
        if (!condition)
            throw new InvalidOperationException("Admin write assertion failed.");
    }
}
