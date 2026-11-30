using System.Text.Json;
using System.Text.Json.Serialization;
using ImagingAI.Api.Contracts.AdminUsers;
using Microsoft.AspNetCore.Mvc;
using V = ImagingAI.Api.Contracts.AdminUsers.AdminUserContractValidation;

internal static class AdminUserContractTests
{
    private static readonly JsonSerializerOptions Json = new JsonOptions().JsonSerializerOptions;

    static AdminUserContractTests() => Json.Converters.Add(new JsonStringEnumConverter());

    internal static void Register(Action<string, Func<Task>> register)
    {
        void Add(string name, Action test) => register("Phase83_" + name, () =>
        {
            test();
            return Task.CompletedTask;
        });

        Add("response_shape_roles_email_utc", ResponseShape);
        Add("role_validation", Roles);
        Add("username_boundaries", Username);
        Add("display_name_and_presence", DisplayName);
        Add("active_presence", Active);
        Add("email_validation", Email);
        Add("pagination_search_and_id", Query);
        Add("if_match", IfMatch);
        Add("problem_shape_and_redaction", Problems);
        Add("request_rejects_server_owned_fields", ServerOwnedFields);
    }

    private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Json)!;
    private static JsonElement Write<T>(T value) => JsonSerializer.SerializeToElement(value, Json);

    private static void Check(bool condition)
    {
        if (!condition)
            throw new InvalidOperationException("Admin contract assertion failed.");
    }

    private static void CheckFields(JsonElement value, params string[] names) =>
        Check(value.EnumerateObject().Select(property => property.Name).Order().SequenceEqual(names.Order()));

    private static void Reject<T>(string json)
    {
        try
        {
            _ = Read<T>(json);
        }
        catch (JsonException)
        {
            return;
        }
        throw new InvalidOperationException("Expected JSON contract rejection.");
    }

    private static void ResponseShape()
    {
        var admin = new AdminRole("SYSTEM_ADMIN", "Administrator");
        var reviewer = new AdminRole("MEDICAL_REVIEWER", "Reviewer");
        var time = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.FromHours(8));
        var unbound = new AdminEmailStatus(false, time);
        var single = new AdminUserSummary(1, "test-admin", null, true, admin, null, unbound, null);
        var detail = new AdminUserDetail(2, "test-dual", "Test", true, admin, reviewer,
            new AdminEmailStatus(true, time), time, false, false, false);

        var list = Write(new AdminUserListResponse([single, detail], 1, 25, 2));
        CheckFields(list, "items", "page", "pageSize", "totalCount");
        var summary = list.GetProperty("items")[0];
        CheckFields(summary, "userId", "username", "displayName", "isActive",
            "primaryRole", "secondaryRole", "email", "lastLoginAt");
        CheckFields(list.GetProperty("items")[1], "userId", "username", "displayName",
            "isActive", "primaryRole", "secondaryRole", "email", "lastLoginAt");
        Check(summary.GetProperty("secondaryRole").ValueKind == JsonValueKind.Null);
        Check(summary.GetProperty("lastLoginAt").ValueKind == JsonValueKind.Null);

        var output = Write(detail);
        CheckFields(output, "userId", "username", "displayName", "isActive", "primaryRole",
            "secondaryRole", "email", "lastLoginAt", "developmentAdmitted",
            "passwordInitialized", "isProtectedServiceAccount");
        Check(output.GetProperty("secondaryRole").GetProperty("code").GetString() == "MEDICAL_REVIEWER");
        Check(output.GetProperty("lastLoginAt").GetDateTimeOffset().Offset == TimeSpan.Zero);
        Check(output.GetProperty("lastLoginAt").GetDateTimeOffset() == time);
        var email = output.GetProperty("email");
        CheckFields(email, "state", "maskedAddress", "verifiedAt");
        Check(email.GetProperty("state").GetString() == "verified");
        Check(email.GetProperty("maskedAddress").GetString() == "***@***");
        Check(email.GetProperty("verifiedAt").GetDateTimeOffset().Offset == TimeSpan.Zero);
        Check(email.GetProperty("verifiedAt").GetDateTimeOffset() == time);
        Check(Write(unbound).GetProperty("maskedAddress").ValueKind == JsonValueKind.Null);
        Check(Write(unbound).GetProperty("verifiedAt").ValueKind == JsonValueKind.Null);
        Check(Write(unbound).GetProperty("state").GetString() == "unbound");
        var pending = Write(new AdminEmailStatus(true, null));
        Check(pending.GetProperty("state").GetString() == "pendingVerification");
        Check(pending.GetProperty("maskedAddress").GetString() == "***@***");
        Check(pending.GetProperty("verifiedAt").ValueKind == JsonValueKind.Null);
        var roles = Write(new AdminRoleListResponse([admin, reviewer]));
        CheckFields(roles, "items");
        CheckFields(roles.GetProperty("items")[0], "code", "displayName");
    }

    private static void Roles()
    {
        Check(V.IsValid(Read<ReplaceAdminUserRolesRequest>("""{"primaryRoleCode":"SYSTEM_ADMIN"}""")));
        Check(V.IsValid(Read<ReplaceAdminUserRolesRequest>(
            """{"primaryRoleCode":"SYSTEM_ADMIN","secondaryRoleCode":"MEDICAL_REVIEWER"}""")));
        Check(!V.IsValid(Read<ReplaceAdminUserRolesRequest>("""{"secondaryRoleCode":"SYSTEM_ADMIN"}""")));
        Check(!V.AreRolesValid(new("SYSTEM_ADMIN", "SYSTEM_ADMIN")));
        Check(!V.AreRolesValid(new("SYSTEM_ADMIN", "UNKNOWN")));
        Check(!V.AreRolesValid(new("system_admin", null)));
    }

    private static void Username()
    {
        Check(V.IsUsernameValid("Ab0"));
        Check(V.IsUsernameValid(new string('a', 32)));
        Check(V.IsUsernameValid("Ab0._-"));
        foreach (var value in new[] { "ab", new string('a', 33), "abc\n", "abc\0", "a b", "中文a", "a/b" })
            Check(!V.IsUsernameValid(value));
        Check(V.IsValid(Read<CreateAdminUserRequest>(
            """{"username":"Test-user","primaryRoleCode":"SYSTEM_ADMIN"}""")));
    }

    private static void DisplayName()
    {
        Reject<UpdateAdminUserProfileRequest>("{}");
        foreach (var json in new[] { """{"displayName":null}""", """{"displayName":""}""", """{"displayName":"   "}""" })
            Check(V.TryNormalizeDisplayName(Read<UpdateAdminUserProfileRequest>(json).DisplayName, out var name) &&
                name is null);
        Check(V.TryNormalizeDisplayName("  測試 Alice  ", out var normalized) && normalized == "測試 Alice");
        Check(V.TryNormalizeDisplayName(new string('中', 100), out _));
        Check(!V.TryNormalizeDisplayName(new string('a', 101), out _));
        Check(!V.TryNormalizeDisplayName("Alice\n", out _));
    }

    private static void Active()
    {
        Reject<SetAdminUserActiveRequest>("{}");
        Reject<SetAdminUserActiveRequest>("""{"isActive":null}""");
        Check(Read<SetAdminUserActiveRequest>("""{"isActive":true}""").IsActive);
        Check(!Read<SetAdminUserActiveRequest>("""{"isActive":false}""").IsActive);
    }

    private static void Email()
    {
        Check(V.IsValid(Read<ReplaceAdminUserEmailRequest>("""{"email":"Example.User@example.com"}""")));
        foreach (var value in new[] { "invalid", "user@example.com ", "user\t@example.com", "Label<user@example.com>" })
            Check(!V.IsEmailValid(value));
        var domain = string.Join(".", new string('b', 63), new string('c', 63), new string('d', 58), "com");
        var max = new string('a', 63) + "@" + domain;
        Check(max.Length == 254 && V.IsEmailValid(max) && !V.IsEmailValid("a" + max));
    }

    private static void Query()
    {
        var defaults = Read<AdminUserListQuery>("{}");
        Check(defaults.Page == 1 && defaults.PageSize == 25 && V.TryGetPageOffset(defaults, out var first) && first == 0);
        Check(V.TryGetPageOffset(new(Page: 2, PageSize: 100), out var second) && second == 100);
        Check(V.TryGetPageOffset(new(Page: int.MaxValue, PageSize: 1), out var last) && last == int.MaxValue - 1);
        foreach (var query in new AdminUserListQuery[] { new(Page: 0), new(PageSize: 0), new(PageSize: 101),
                     new(Page: int.MaxValue, PageSize: 2), new(Search: new string('a', 101)),
                     new(Search: "test\n"), new(RoleCode: "UNKNOWN") })
            Check(!V.IsValid(query));
        Check(V.IsValid(new AdminUserListQuery(Search: new string('中', 100), RoleCode: "MEDICAL_REVIEWER")));
        Check(V.IsUserIdValid(1) && V.IsUserIdValid(long.MaxValue) && !V.IsUserIdValid(0) && !V.IsUserIdValid(-1));
    }

    private static void IfMatch()
    {
        Check(V.ValidateIfMatch(null)?.Status == 428);
        foreach (var value in new[] { "", "*", "W/\"v1\"", "v1", "\"a\", \"b\"", "\"a b\"", "\"a\n\"" })
            Check(V.ValidateIfMatch(value)?.Status == 400);
        Check(V.ValidateIfMatch(" \t\"Opaque-Value_7\" ") is null);
        Check(V.ValidateIfMatch("\"opaque,tag\"") is null);
        Check(AdminUserProblem.Create(AdminUserError.StaleVersion).Status == 412);
    }

    private static void Problems()
    {
        const string invalidEmail = "synthetic@example.com ";
        Check(!V.IsEmailValid(invalidEmail));
        var problem = Write(AdminUserProblem.Create(AdminUserError.InvalidEmail));
        CheckFields(problem, "type", "title", "status", "code", "traceId", "errors");
        Check(!problem.GetRawText().Contains("synthetic@", StringComparison.Ordinal));
        Check(!problem.GetRawText().Contains("example.com", StringComparison.Ordinal));
        CheckFields(problem.GetProperty("errors"), "email");
        var statuses = Enum.GetValues<AdminUserError>().Select(error => AdminUserProblem.Create(error).Status);
        Check(statuses.Distinct().Order().SequenceEqual(new[] { 400, 401, 403, 404, 409, 412, 428, 429, 503 }));
        CheckFields(Write(AdminUserProblem.Create(AdminUserError.Unavailable)),
            "type", "title", "status", "code", "traceId");
        Check(AdminUserProblem.ContentType == "application/problem+json");
    }

    private static void ServerOwnedFields()
    {
        foreach (var field in new[] { "actor", "passwordHash", "emailVerifiedAt", "emailVerificationState",
                     "developmentAdmitted", "passwordInitialized", "authVersion", "isActive" })
            Reject<CreateAdminUserRequest>($$"""{"username":"test-admin","primaryRoleCode":"SYSTEM_ADMIN","{{field}}":"synthetic"}""");
        Reject<UpdateAdminUserProfileRequest>("""{"displayName":null,"actor":12}""");
        Reject<ReplaceAdminUserEmailRequest>("""{"email":"test@example.com","emailVerifiedAt":null}""");
        Reject<ReplaceAdminUserRolesRequest>("""{"primaryRoleCode":"SYSTEM_ADMIN","actor":12}""");
        Reject<SetAdminUserActiveRequest>("""{"isActive":false,"authVersion":12}""");
        Reject<ResetAdminUserMfaRequest>("""{"reasonCode":"userRequest","otp":"synthetic"}""");
        Reject<StartAdminUserPasswordResetRequest>("""{"reasonCode":"userRequest","password":"synthetic"}""");
        Check(V.IsValid(Read<ResetAdminUserMfaRequest>("""{"reasonCode":"userRequest"}""")));
        Check(!V.IsValid(Read<StartAdminUserPasswordResetRequest>("""{"reasonCode":"free text"}""")));
    }
}
