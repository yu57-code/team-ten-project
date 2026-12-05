
using Microsoft.EntityFrameworkCore;
using ImagingAI.Api.Data;
using Microsoft.AspNetCore.DataProtection;
using System.Text.Json.Serialization;
using ImagingAI.Api.Services;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Controllers;
using ImagingAI.Api.Services.AdminUsers;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDataProtection();
if (builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Ocr:Enabled"))
{
    builder.Services.AddSingleton<IExtractedFieldsStore, PrivateJsonFieldsStore>();
    builder.Services.AddHostedService<PdfOcrWorker>();
}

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
if (developmentAuthEnabled && builder.Configuration.GetValue<bool>(LoginActivityWriter.EnableKey))
    builder.Services.AddScoped<LoginActivityWriter>();
var initializationEnabled = developmentAuthEnabled && builder.Configuration.GetValue<bool>(AccountInitializationEndpoints.EnableKey);
if (initializationEnabled)
{
    builder.Services.AddSingleton<AccountInitializationAntiforgery>();
    builder.Services.AddSingleton<AccountInitializationService.Flows>();
    builder.Services.AddSingleton<AccountInitializationService.DeliveryQueue>();
    builder.Services.AddHostedService(services => services.GetRequiredService<AccountInitializationService.DeliveryQueue>());
    builder.Services.AddScoped<AccountInitializationService>();
}
using var adminReadTag = developmentAuthEnabled ? AdminUserEntityTag.FromConfiguration(builder.Configuration) : null;
var adminWritesEnabled = adminReadTag is not null && builder.Configuration.GetValue<bool>(AdminUserWriteEndpoints.EnableKey);
if (adminWritesEnabled)
{
    builder.Services.AddSingleton<AdminUserWriteEndpoints.CreateIntents>();
    builder.Services.AddScoped<AdminUserStepUpStore>();
    builder.Services.AddScoped<AdminUserCreateService>();
    builder.Services.AddScoped<AdminUserWriteService>();
}
if (developmentAuthEnabled)
{
    builder.Services.AddSystemAdminAuthorization();
    builder.Services.AddSingleton<AdminSessionAntiforgery>();
    builder.Services.AddMedicalReviewerAuthorization();
    builder.Services.AddSingleton<ReviewerSessionAntiforgery>();
    builder.Services.AddScoped<ReviewerCaseScope>();
    builder.Services.AddScoped<ReviewerStructuredOutputService>();
    builder.Services.AddScoped<ReviewerActivityService>();
    builder.Services.AddScoped<UploadCsrfFilter>();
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
builder.Services.AddScoped<IMrnWorkflowRepository, MrnWorkflowRepository>();
builder.Services.AddScoped<MrnSourceCheckpoint>();
builder.Services.AddScoped<MrnRevalidationService>();
builder.Services.AddScoped<MrnResumeService>();
builder.Services.AddScoped<ProtectedFormalMrnWorkStore>();
builder.Services.AddScoped<FormalMrnWorkJournal>();

// ==========================================
// 新增：待覆核 API 服務
// ==========================================

// Scoped：使用 EF Core DbContext 查詢 PostgreSQL
builder.Services.AddScoped<ReviewService>();
builder.Services.AddScoped<OcrReviewService>();
builder.Services.AddScoped<DashboardService>();
builder.Services.AddScoped<AuditService>();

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
if (developmentAuthEnabled)
{
    app.MapReviewerSecurity();
    app.MapReviewerStructuredOutputs();
    app.MapReviewerActivity();
}
if (adminReadTag is not null)
    app.MapAdminUserReads();
if (adminWritesEnabled)
    app.MapAdminUserWrites();
if (initializationEnabled)
    app.MapAccountInitialization();

// ==========================================
// 6. 啟動 API
// ==========================================

app.Run();
