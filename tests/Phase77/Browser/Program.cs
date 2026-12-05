using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Controllers;
using ImagingAI.Api.Services;
using ImagingAI.Api.Services.AdminUsers;
using ImagingAI.Api.Contracts.AdminUsers;
using ImagingAI.Api.Data;
using Microsoft.EntityFrameworkCore;

var root = Directory.GetCurrentDirectory();
var mode = args.SingleOrDefault() ?? "smoke";
if (mode is not ("quick" or "smoke" or "race" or "timed" or "outage" or "completion" or "api-child" or "admin-users" or "admin-writes")) return 2;
var adminWrites = mode == "admin-writes";
var adminHost = mode == "admin-users" || adminWrites;
if (!File.Exists(Path.Combine(root, "frontend", "ImagingAI.Web", "ImagingAI.Web.csproj")) ||
    !File.Exists(Environment.GetEnvironmentVariable("PHASE77_CHROMIUM"))) return 2;
if (mode != "api-child" && System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(x => x.Port is 7018 or 7090 or 17446 or 17447 or 17448 or 17449)) return 2;
var sender = new Sender();
string? controlPath = null;
long Version(long id) => id == 413570438 && controlPath is not null && File.Exists(controlPath + ".auth-version") ? 2 : 1;
bool IsActive(long id) => id != 413570438 || controlPath is null || !File.Exists(controlPath + ".disabled");
DateTime? VerifiedAt(long id) =>
    id == 413570438 && controlPath is not null && File.Exists(controlPath + ".email-unverified")
        ? null : DateTime.UnixEpoch;
string CurrentRole(long id) => id == 413570438 && controlPath is not null &&
    File.Exists(controlPath + ".changed-role") ? "MEDICAL_REVIEWER" : Primary(id);
if (mode == "api-child")
{
    if (!Console.IsOutputRedirected) return 2;
    sender.Deliver = Console.WriteLine;
    await using var owned = BuildApi();
    await owned.RunAsync();
    return 0;
}

WebApplication BuildApi()
{
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
    builder.Logging.ClearProviders();
    var testConfig = new Microsoft.Extensions.Configuration.ConfigurationManager();
    testConfig["Auth:EnableDevelopmentLogin"] = "true";
    builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback,7090,l=>l.UseHttps()));
    var mvc = builder.Services.AddControllers().AddApplicationPart(typeof(AuthController).Assembly);
    mvc.ConfigureApplicationPartManager(m => m.FeatureProviders.Add(new AuthOnly()));
    builder.Services.AddSingleton(new AuthProtection(new EphemeralDataProtectionProvider()));
    AuthRegistration.AddDevelopmentAuth(mvc,builder.Environment,testConfig);
    builder.Services.RemoveAll<AuthService>();
    builder.Services.RemoveAll<EmailOtpService>();
    builder.Services.AddSingleton<IEmailOtpSender>(sender);
    builder.Services.AddScoped(sp => new AuthService((name,_) => Task.FromResult<AuthService.AccountCredentials?>(name is "413570452" or "413570438" or "413570359" ? Credentials(name, IsActive(long.Parse(name))) with { AuthVersion = Version(long.Parse(name)) } : null),
    builder.Environment, sp.GetRequiredService<ILogger<AuthService>>(),
    (id,_) => Task.FromResult<AuthService.AccountRoles?>(new(id,id.ToString(),IsActive(id),CurrentRole(id),id==413570452,id==413570452?"SYSTEM_ADMIN":null,Version(id))),
    sp.GetRequiredService<AuthSessionStore>()));
    builder.Services.AddScoped(sp => new EmailOtpService((id,_) => Task.FromResult<EmailOtpAccount?>(new(id,id.ToString(),IsActive(id),
    adminWrites ? $"fixture-{id}@example.invalid" : "synthetic@example.invalid",
    VerifiedAt(id),CurrentRole(id),id==413570452?2:null,id==413570452?"SYSTEM_ADMIN":null,Version(id))),
    sp.GetRequiredService<EmailOtpChallengeStore>(),sender,TimeProvider.System,sp.GetRequiredService<EmailOtpOptions>()));
    if (adminHost)
    {
        builder.Services.AddSystemAdminAuthorization();
        builder.Services.AddAdminReadAuthorizationResponses();
        builder.Services.AddSingleton<AdminUserEntityTag>();
        builder.Services.AddSingleton<IAdminUserReadStore>(_ => new BrowserAdminStore(
            () => controlPath is not null && File.Exists(controlPath + ".hide-last-row")));
    }
    if (adminWrites)
    {
        builder.Configuration["AdminUsers:EnableLifecycle"] = "true";
        builder.Configuration["AdminUsers:EnableAdministratorChanges"] = "true";
        builder.Services.AddSingleton(new EmailOtpOptions { AccountCreates = 12, AccountSends = 12 });
        builder.Services.AddSingleton(new DevelopmentAuthRateLimiter(new BrowserRateClock(
            () => controlPath is not null && File.Exists(controlPath + ".rate-window"))));
        builder.Services.AddSingleton<AdminSessionAntiforgery>();
        builder.Services.AddSingleton<AdminUserWriteEndpoints.CreateIntents>();
        builder.Services.AddScoped<AdminUserStepUpStore>();
        builder.Services.AddScoped<AdminUserCreateService>();
        builder.Services.AddScoped<AdminUserWriteService>();
        // Exercise real routing, authorization, CSRF and proofs with a deliberately unavailable store.
        builder.Services.AddDbContext<ImagingAiDbContext>(options =>
            options.UseNpgsql("Host=127.0.0.1;Port=1;Database=disabled;Username=disabled;Timeout=1"));
        sender.ExpectedRecipient = "fixture-413570452@example.invalid";
    }
    var api=builder.Build();
    if (adminHost)
    {
        api.UseRouting();
        api.UseApiSecurityBoundary(true);
        api.UseAuthentication();
    }
    api.UseDevelopmentAuthBoundary(true);
    if (adminHost)
    {
        api.UseAuthorization();
        api.MapAdminUserReads();
        if (adminWrites)
            api.MapAdminUserWrites();
    }
    api.MapControllers();
    return api;
}
await using var app = mode == "outage" ? null : BuildApi();
Process? apiChild = null;
if (app is not null) await app.StartAsync();
var webInfo=new ProcessStartInfo("dotnet") { WorkingDirectory=Path.Combine(root,"frontend","ImagingAI.Web"), UseShellExecute=false,
 RedirectStandardOutput=true, RedirectStandardError=true };
foreach(var arg in new[]{"run","--no-build","--no-launch-profile","--","--urls","https://localhost:7018"}) webInfo.ArgumentList.Add(arg);
webInfo.Environment["ASPNETCORE_ENVIRONMENT"]="Development";
webInfo.Environment["Auth__EnableDevelopmentLogin"]="true";
webInfo.Environment["AdminUsers__EnableWrites"] = adminWrites ? "true" : "false";
webInfo.Environment["AdminUsers__EnableLifecycle"] = adminWrites ? "true" : "false";
webInfo.Environment["AdminUsers__EnableAdministratorChanges"] = adminWrites ? "true" : "false";
webInfo.Environment["ReverseProxy__Clusters__backend__Destinations__destination1__Address"]="https://localhost:7090/";
var testAppData = Directory.CreateTempSubdirectory("phase77-web-");
if (mode == "completion" || adminHost) controlPath = Path.Combine(testAppData.FullName, "control");
webInfo.Environment["APPDATA"] = testAppData.FullName;
webInfo.Environment["DOTNET_ENVIRONMENT"] = "Development";
foreach (var key in webInfo.Environment.Keys.Where(k => k.StartsWith("EmailOtp__", StringComparison.OrdinalIgnoreCase)).ToArray())
    webInfo.Environment.Remove(key);
using var web=Process.Start(webInfo)!;
web.BeginOutputReadLine();web.BeginErrorReadLine();
try
{
    using var http=new HttpClient(){Timeout=TimeSpan.FromSeconds(3)};
    if (mode == "outage")
    {
        apiChild = StartApiChild();
        await VerifyApi(http, apiChild);
    }
    var ready=false;
    for(var i=0;i<40&&!web.HasExited;i++)
    {
        try { using var result=await http.GetAsync("https://localhost:7018/login"); if(result.IsSuccessStatusCode){ready=true;break;} }
        catch(HttpRequestException){} catch(TaskCanceledException){}
        await Task.Delay(250);
    }
    if(!ready)throw new InvalidOperationException("Web readiness failed");
    var browser=new ProcessStartInfo("node"){UseShellExecute=false,RedirectStandardInput=true};
    browser.ArgumentList.Add("--use-system-ca");
    browser.Environment["PHASE77_CONTROL"] = Path.Combine(testAppData.FullName, "control");
    browser.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory,"acceptance.mjs"));
    browser.ArgumentList.Add(mode);
    if (controlPath is not null)
        File.WriteAllText(controlPath + ".otp-count", "0");
    using var process=Process.Start(browser)!;
    var delivered = 0;
    sender.Deliver = code =>
    {
        if (controlPath is not null)
            File.WriteAllText(controlPath + ".otp-count", Interlocked.Increment(ref delivered).ToString());
        process.StandardInput.WriteLine(code);
        process.StandardInput.Flush();
    };
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(mode == "timed" ? 36 : mode is "completion" or "admin-users" ? 6 : 3));
    try
    {
        if (mode != "outage") await process.WaitForExitAsync(deadline.Token);
        else
        {
            var control = Path.Combine(testAppData.FullName, "control");
            while (!process.HasExited)
            {
                if (File.Exists(control + ".stop") && !File.Exists(control + ".stopped"))
                {
                    await StopApiChild(apiChild!);
                    apiChild = null;
                    if (System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties()
                        .GetActiveTcpListeners().Any(x => x.Port == 7090))
                        throw new InvalidOperationException("Owned API exited but 7090 is still listening");
                    await File.WriteAllTextAsync(control + ".stopped", "exit-and-port-confirmed", deadline.Token);
                }
                if (File.Exists(control + ".restart") && !File.Exists(control + ".restarted"))
                {
                    apiChild = StartApiChild();
                    await VerifyApi(http, apiChild);
                    await File.WriteAllTextAsync(control + ".restarted", "ready", deadline.Token);
                }
                await Task.Delay(100, deadline.Token);
            }
        }
        return process.ExitCode;
    }
    finally { if(!process.HasExited)process.Kill(entireProcessTree:true); }
}
finally
{
    if(!web.HasExited){web.Kill(entireProcessTree:true);await web.WaitForExitAsync();}
    if (app is not null) await app.StopAsync();
    if (apiChild is not null) await StopApiChild(apiChild);
    testAppData.Delete(recursive: true);
}
Process StartApiChild()
{
    var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
    start.ArgumentList.Add(typeof(Sender).Assembly.Location);
    start.ArgumentList.Add("api-child");
    var child = Process.Start(start)!;
    child.OutputDataReceived += (_, e) =>
    {
        if (e.Data is { Length: 6 } code && code.All(char.IsAsciiDigit))
            sender.Deliver?.Invoke(code);
    };
    child.BeginOutputReadLine();
    child.BeginErrorReadLine();
    return child;
}

static async Task StopApiChild(Process child)
{
    using (child)
    {
        if (!child.HasExited) child.Kill(entireProcessTree: true);
        await child.WaitForExitAsync();
    }
}

static async Task VerifyApi(HttpClient http, Process child)
{
    for (var i = 0; i < 40 && !child.HasExited; i++)
    {
        try
        {
            using var reply = await http.GetAsync("https://localhost:7090/api/auth/csrf");
            if (reply.IsSuccessStatusCode) return;
        }
        catch (HttpRequestException) { }
        catch (TaskCanceledException) { }
        await Task.Delay(250);
    }
    throw new InvalidOperationException("Isolated API child did not accept HTTPS");
}
static string Primary(long id)=>id==413570438?"SYSTEM_ADMIN":"MEDICAL_REVIEWER";
static AuthService.AccountCredentials Credentials(string name, bool isActive)
{
    var id=long.Parse(name);
    return new(id,name,new PasswordHasher<object>().HashPassword(new object(),"phase75-test-password"),
        isActive,Primary(id),id==413570452,id==413570452?"SYSTEM_ADMIN":null);
}
sealed class Sender : IEmailOtpSender
{
    public Action<string>? Deliver {get;set;}
    public string? ExpectedRecipient { get; set; }
    public Task SendAsync(string email,string code,CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (ExpectedRecipient is not null && email != ExpectedRecipient)
            throw new InvalidOperationException("Unexpected synthetic OTP recipient");
        (Deliver ?? throw new InvalidOperationException())(code);
        return Task.CompletedTask;
    }
}

sealed class BrowserRateClock(Func<bool> nextWindow) : TimeProvider
{
    public override long GetTimestamp() =>
        base.GetTimestamp() + (nextWindow() ? 61 * TimestampFrequency : 0);
}
sealed class BrowserAdminStore(Func<bool> hideLastRow) : IAdminUserReadStore
{
    private static readonly AdminRole Admin = new("SYSTEM_ADMIN", "Fixture Admin");
    private static readonly AdminRole Reviewer = new("MEDICAL_REVIEWER", "Fixture Reviewer");
    private static readonly AdminUserSummary[] Users =
    [
        new(1, "fixture-alpha", "合成姓名", true, Admin, Reviewer, new(true, null), null),
        new(2, "fixture-beta", null, false, Reviewer, null, new(false, null), null),
        new(3, "fixture-gamma", null, true, Admin, null, new(true, DateTimeOffset.UnixEpoch), null)
    ];

    public async Task<AdminUserListResponse> ListAsync(AdminUserListQuery query, CancellationToken token)
    {
        if (query.Search == "alpha")
            await Task.Delay(1200, token);
        var rows = Users.Where(row =>
            (!hideLastRow() || row.UserId != 3) &&
            (query.IsActive is null || row.IsActive == query.IsActive) &&
            (string.IsNullOrEmpty(query.RoleCode) || row.PrimaryRole.Code == query.RoleCode || row.SecondaryRole?.Code == query.RoleCode) &&
            (string.IsNullOrEmpty(query.Search) || row.Username.Contains(query.Search) || row.DisplayName?.Contains(query.Search) == true))
            .ToArray();
        return new(rows.Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToArray(), query.Page, query.PageSize, rows.Length);
    }

    public Task<AdminUserDetailResult?> GetAsync(long userId, CancellationToken token)
    {
        var row = Users.SingleOrDefault(user => user.UserId == userId);
        return Task.FromResult<AdminUserDetailResult?>(row is null ? null : new(
            new(row.UserId, row.Username, row.DisplayName, row.IsActive, row.PrimaryRole,
                row.SecondaryRole, row.Email, row.LastLoginAt, true, false, false), 1));
    }

    public Task<AdminRoleListResponse> ListRolesAsync(CancellationToken token) =>
        Task.FromResult(new AdminRoleListResponse([Reviewer, Admin]));
}
sealed class AuthOnly : IApplicationFeatureProvider<ControllerFeature>
{
    public void PopulateFeature(IEnumerable<ApplicationPart> parts,ControllerFeature feature)
    {
        foreach(var c in feature.Controllers.Where(c=>c.AsType()!=typeof(AuthController)).ToArray()) feature.Controllers.Remove(c);
    }
}






