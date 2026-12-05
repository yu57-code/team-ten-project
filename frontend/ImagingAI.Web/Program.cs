using ImagingAI.Web.Components;
using ImagingAI.Web.Services;
using ImagingAI.Web.Services.Interfaces;
using ImagingAI.Web.Services.Mock;
using Yarp.ReverseProxy.Configuration;
using ImagingAI.Web.Services.Auth;
using MudBlazor;
using MudBlazor.Services;

var builder = WebApplication.CreateBuilder(args);

// ==========================================
// 1. Blazor 與 MudBlazor
// ==========================================

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var developmentWebIdentityEnabled =
    builder.Services.AddDevelopmentWebIdentity(builder.Environment, builder.Configuration);

builder.Services.AddMudServices(config =>
{
    config.SnackbarConfiguration.PositionClass =
        Defaults.Classes.Position.BottomRight;

    config.SnackbarConfiguration.ShowCloseIcon = true;

    config.SnackbarConfiguration.VisibleStateDuration = 3000;
});

if (developmentWebIdentityEnabled)
{
    builder.Services.AddScoped<ImagingAI.Web.Services.Api.ApiUserService>();
    builder.Services.AddScoped<IUploadService, ImagingAI.Web.Services.Api.ApiUploadService>();
    builder.Services.AddScoped<ImagingAI.Web.Services.Api.ApiCaseService.ReviewerDashboard>();
    builder.Services.AddScoped<ImagingAI.Web.Services.Api.ReviewerStructuredOutputClient>();
    builder.Services.AddScoped<ImagingAI.Web.Services.Api.ReviewerActivityClient>();
    builder.Services.AddScoped<ImagingAI.Web.Services.Api.ApiNavBadgeService.ReviewerDashboardBadges>();
    builder.Services.AddScoped<ImagingAI.Web.Services.Api.ApiExceptionService.ReviewerQueue>();
    builder.Services.AddReverseProxy().LoadFromMemory(
        DevAuthWebRegistration.AuthProxyRoutes,
        [new ClusterConfig
        {
            ClusterId = DevAuthWebRegistration.AuthProxyCluster,
            Destinations = new Dictionary<string, DestinationConfig>
            {
                ["backend"] = new() { Address = "https://localhost:7090/" }
            }
        }]);
}
else
{
    builder.Services.AddScoped<IAuthService, MockAuthService>();
    builder.Services.AddSingleton<MockDataStore>();
    builder.Services.AddSingleton<INavBadgeService, MockNavBadgeService>();
    builder.Services.AddSingleton<ICaseService, MockCaseService>();
    builder.Services.AddSingleton<IUploadService, MockUploadService>();
    builder.Services.AddSingleton<IExceptionService, MockExceptionService>();
    builder.Services.AddSingleton<IAuditService, MockAuditService>();
    builder.Services.AddSingleton<ISystemMonitorService, MockSystemMonitorService>();
    builder.Services.AddSingleton<IUserService, MockUserService>();
    builder.Services.AddSingleton<ISettingsService, MockSettingsService>();
    builder.Services.AddSingleton<IFhirConnectionTester, MockFhirConnectionTester>();
}

// 瀏覽器下載
builder.Services.AddScoped<BrowserDownloadService>();

var app = builder.Build();

// ==========================================
// 8. HTTP Middleware
// ==========================================

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler(
        "/Error",
        createScopeForErrors: true);

    app.UseHsts();
}

if (developmentWebIdentityEnabled)
    app.UseDevelopmentWebLoopback();

app.UseHttpsRedirection();

app.UseStaticFiles();

if (developmentWebIdentityEnabled)
{
    app.UseAuthentication();
    app.UseDevelopmentWebIdentity();
}

app.UseAntiforgery();

// ==========================================
// 9. 路由設定
// ==========================================

if (developmentWebIdentityEnabled)
    app.MapReverseProxy();

// Blazor 頁面
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// ==========================================
// 10. 啟動前端
// ==========================================

app.Run();