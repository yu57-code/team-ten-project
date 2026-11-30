
using Microsoft.EntityFrameworkCore;
using ImagingAI.Api.Data;
using Microsoft.AspNetCore.DataProtection;
using System.Text.Json.Serialization;
using ImagingAI.Api.Services;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Services.AdminUsers;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDataProtection();

builder.Services.AddDbContext<ImagingAiDbContext>(options =>
    options.UseNpgsql(
        builder.Configuration.GetConnectionString("DefaultConnection")
    )
);

// ==========================================
// 1. 註冊服務
// ==========================================

// Controller 註冊
// Enum 使用文字格式傳送
var mvc = builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(
            new JsonStringEnumConverter());
    });
var developmentAuthEnabled = AuthRegistration.AddDevelopmentAuth(mvc, builder.Environment, builder.Configuration);
using var adminReadTag = developmentAuthEnabled ? AdminUserEntityTag.FromConfiguration(builder.Configuration) : null;
if (developmentAuthEnabled)
{
    builder.Services.AddSystemAdminAuthorization();
    builder.Services.AddSingleton<AdminSessionAntiforgery>();
}
if (adminReadTag is not null)
{
    builder.Services.AddSingleton(adminReadTag);
    builder.Services.AddScoped<IAdminUserReadStore, EfAdminUserReadStore>();
    builder.Services.AddAdminReadAuthorizationResponses();
}




// ==========================================
// 異常佇列服務（保留 Mock）
// ==========================================

// 每個請求使用 Scoped DbContext 讀取 PostgreSQL 異常佇列。
builder.Services.AddScoped<ExceptionService>();
builder.Services.AddScoped<MrnEvidenceService>();
builder.Services.AddScoped<IMrnCorrectionAccess>(services => services.GetRequiredService<MrnEvidenceService>());
builder.Services.AddScoped<IMrnCorrectionRepository, NpgsqlMrnCorrectionRepository>();
builder.Services.AddScoped<IProtectedMrnCorrectionStore, ProtectedMrnCorrectionStore>();
builder.Services.AddScoped<MrnCorrectionService>();

// ==========================================
// 新增：待覆核 API 服務
// ==========================================

// Scoped：使用 EF Core DbContext 查詢 PostgreSQL
builder.Services.AddScoped<ReviewService>();

// ==========================================
// 2. 建立應用程式
// ==========================================

var app = builder.Build();

app.UseRouting();
app.UseApiSecurityBoundary(developmentAuthEnabled);
app.UseDevelopmentAuthBoundary(developmentAuthEnabled);

if (developmentAuthEnabled)
    app.UseAuthentication();

app.UseAuthorization();

app.MapControllers();
if (adminReadTag is not null)
    app.MapAdminUserReads();

// ==========================================
// 6. 啟動 API
// ==========================================

app.Run();
