using System.Globalization;
using System.Text.Json;
using Microsoft.JSInterop;

namespace ImagingAI.Web.Services.Api;

internal sealed class ApiUserService(IJSRuntime js) : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private Task<IJSObjectReference>? module;

    internal Task<ReadResult<UserPage>> ListAsync(string search, string? role, bool? active, int page, int size) =>
        ReadAsync<UserPage>("listUsers", search, role, active, page, size);

    internal Task<ReadResult<UserDetail>> GetAsync(long id) =>
        ReadAsync<UserDetail>("getUser", id.ToString(CultureInfo.InvariantCulture));

    internal Task<ReadResult<RoleList>> RolesAsync() => ReadAsync<RoleList>("listRoles");

    private async Task<ReadResult<T>> ReadAsync<T>(string operation, params object?[] args) where T : class
    {
        try
        {
            module ??= js.InvokeAsync<IJSObjectReference>("import", "./js/adminUsers.js").AsTask();
            var response = await (await module).InvokeAsync<BrowserReply>(operation, args);
            if (response.Status != 200)
                return new(response.Status, null, null);
            var value = JsonSerializer.Deserialize<T>(response.Body ?? "", Json);
            return value is null ? new(0, null, null) : new(200, value, response.ETag);
        }
        catch (Exception error) when (error is JSException or JSDisconnectedException or OperationCanceledException or JsonException)
        {
            return new(0, null, null);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (module?.IsCompletedSuccessfully == true)
        {
            try { await module.Result.DisposeAsync(); }
            catch (JSDisconnectedException) { }
        }
    }

    private sealed record BrowserReply(int Status, string? Body, string? ETag);
    internal sealed record ReadResult<T>(int Status, T? Value, string? ETag);
    internal sealed record UserPage(IReadOnlyList<UserRow> Items, int Page, int PageSize, long TotalCount);
    internal sealed record RoleList(IReadOnlyList<Role> Items);
    internal sealed record Role(string Code, string DisplayName);
    internal sealed record Email(string State, string? MaskedAddress, DateTimeOffset? VerifiedAt);
    internal record UserRow(long UserId, string Username, string? DisplayName, bool IsActive,
        Role PrimaryRole, Role? SecondaryRole, Email Email, DateTimeOffset? LastLoginAt);
    internal sealed record UserDetail(long UserId, string Username, string? DisplayName, bool IsActive,
        Role PrimaryRole, Role? SecondaryRole, Email Email, DateTimeOffset? LastLoginAt,
        bool DevelopmentAdmitted, bool PasswordInitialized, bool IsProtectedServiceAccount)
        : UserRow(UserId, Username, DisplayName, IsActive, PrimaryRole, SecondaryRole, Email, LastLoginAt);
}
