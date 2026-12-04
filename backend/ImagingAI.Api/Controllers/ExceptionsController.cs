using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Data;
using ImagingAI.Api.Models;
using ImagingAI.Api.Models.Database;
using ImagingAI.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ImagingAI.Api.Controllers;

[ApiController]
[Route("api/exceptions")]
public sealed class ExceptionsController(ExceptionService service, ILogger<ExceptionsController> logger)
    : ControllerBase
{
    [HttpGet]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    public Task<IActionResult> GetOpenExceptions(CancellationToken token,
        [FromQuery] ExceptionCategory? category = null) => QueryAsync(async () =>
    {
        if (MedicalReviewerAuthorization.GetActor(User) is not { } actor) return Forbid(AuthRegistration.Scheme);
        if (category.HasValue && !Enum.IsDefined(category.Value)) return BadRequest();
        var items = await service.GetReviewerItemsAsync(HttpContext.RequestServices.GetRequiredService<ReviewerCaseScope>(),
            actor, null, token);
        return Ok(category.HasValue ? items.Where(e => e.Category == category.Value).ToList() : items);
    }, token);

    [HttpGet("summary")]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    public Task<IActionResult> GetSummary(CancellationToken token) =>
        QueryAsync(async () =>
        {
            if (MedicalReviewerAuthorization.GetActor(User) is not { } actor) return Forbid(AuthRegistration.Scheme);
            var items = await service.GetReviewerItemsAsync(HttpContext.RequestServices.GetRequiredService<ReviewerCaseScope>(),
                actor, null, token);
            return Ok(ExceptionService.Summarize(items));
        }, token);

    [HttpGet("{id:long:min(1)}")]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    public Task<IActionResult> GetById(string id, CancellationToken token) => QueryAsync(async () =>
    {
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var key) || key <= 0)
            return NotFound(new { message = "找不到異常紀錄" });
        if (MedicalReviewerAuthorization.GetActor(User) is not { } actor) return Forbid(AuthRegistration.Scheme);
        var items = await service.GetReviewerItemsAsync(HttpContext.RequestServices.GetRequiredService<ReviewerCaseScope>(),
            actor, key, token);
        var item = items.SingleOrDefault();
        return item is null ? NotFound(new { message = "找不到異常紀錄" }) : Ok(item);
    }, token);

    [NonAction]
    public IActionResult ReadOnlyOperation(string id) =>
        StatusCode(501, new ExceptionOperationResponse(false, "目前僅提供唯讀查詢，處置功能尚未開放。"));

    [HttpPost("{id:long:min(1)}/unresolvable")]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    [ServiceFilter(typeof(UploadCsrfFilter))]
    [RequestSizeLimit(16384)]
    public async Task<IActionResult> CloseReviewer(long id, [FromBody] MarkUnresolvableRequest request,
        CancellationToken token)
    {
        if (MedicalReviewerAuthorization.GetActor(User) is not { } actor) return Forbid(AuthRegistration.Scheme);
        try
        {
            await service.CloseReviewerAsync(id, actor, request, RequireSessionAsync, token);
            return Ok(new ExceptionOperationResponse(true, "已標記為無法處理；病例仍維持阻擋。"));
        }
        catch (MrnWorkflowException error)
        {
            return StatusCode(error.Status, new ExceptionOperationResponse(false, error.Status switch
            {
                400 => "請填寫結案原因並重新載入異常版本。",
                404 => "找不到異常紀錄。",
                409 => "異常狀態已變更，請重新載入。",
                _ => "審核授權已失效或暫時無法驗證。"
            }));
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.SerializationFailure)
        {
            return Conflict(new ExceptionOperationResponse(false, "異常狀態已變更，請重新載入。"));
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            logger.LogWarning("Exception closure failed ({ErrorType})", error.GetType().Name);
            return StatusCode(503, new ExceptionOperationResponse(false, "結案結果尚未確認，請重新查詢異常狀態。"));
        }

        async Task RequireSessionAsync()
        {
            if (!await AuthRegistration.RevalidateCurrentSessionAsync(HttpContext, User))
                throw new MrnWorkflowException(AuthRegistration.IsAccountStoreUnavailable(HttpContext) ? 503 : 401,
                    "SESSION_UNAVAILABLE");
        }
    }

    [NonAction]
    public Task<IActionResult> Revalidate(string id, MrnRevalidationRequest request,
        MrnRevalidationService revalidation, CancellationToken token) =>
        RevalidateCoreAsync(id, request, revalidation, null, token);

    [HttpPost("{id:long:min(1)}/revalidate")]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    [ServiceFilter(typeof(UploadCsrfFilter))]
    [RequestSizeLimit(16384)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> RevalidateReviewer(string id, [FromBody] MrnRevalidationRequest request,
        [FromServices] MrnRevalidationService revalidation, CancellationToken token)
    {
        if (MedicalReviewerAuthorization.GetActor(User) is not { } actor)
            return Task.FromResult<IActionResult>(User.Identity?.IsAuthenticated == true
                ? Forbid(AuthRegistration.Scheme) : Challenge(AuthRegistration.Scheme));
        return RevalidateCoreAsync(id, request, revalidation, actor, token);
    }

    [RequestSizeLimit(16384)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    private async Task<IActionResult> RevalidateCoreAsync(string id, MrnRevalidationRequest request,
        MrnRevalidationService revalidation, MedicalReviewerAuthorization.Actor? actor, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var key) || key <= 0)
            return NotFound(new { success = false, code = "NOT_AVAILABLE", message = "找不到可重新驗證的異常。" });
        try
        {
            var (result, status) = actor is null
                ? await revalidation.RevalidateAsync(key, request, Request.Headers["X-Mrn-Review-Credential"].ToString(), token)
                : await revalidation.RevalidateFormalAsync(key, request, actor,
                    HttpContext.RequestServices.GetRequiredService<FormalMrnWorkJournal>(),
                    HttpContext.RequestServices.GetRequiredService<IConfiguration>(), async _ =>
                    {
                        if (!await AuthRegistration.RevalidateCurrentSessionAsync(HttpContext, User))
                            throw AuthRegistration.IsAccountStoreUnavailable(HttpContext)
                                ? new MrnWorkflowException(503, "AUTHORIZATION_UNAVAILABLE")
                                : new MrnWorkflowException(401, "SESSION_EXPIRED");
                    }, token);
            return StatusCode(status, result);
        }
        catch (MrnWorkflowException error)
        {
            var message = error.Code switch
            {
                "INVALID_REQUEST" => "重新驗證請求格式無效。",
                "VERSION_CONFLICT" or "STATE_CONFLICT" => "來源或修正版本已變更，請重新載入。",
                "CORRECTION_REQUIRED" => "尚無可重新驗證的人工修正。",
                "REQUEST_CONFLICT" or "HISTORY_CONFLICT" => "請求識別碼已用於不同內容，請重新載入。",
                _ => "此異常目前無法重新驗證。"
            };
            return StatusCode(error.Status, new { success = false, code = error.Code, message });
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            (error is InvalidDataException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException))
        {
            logger.LogWarning("MRN revalidation source integrity check failed ({ErrorType})", error.GetType().Name);
            return Conflict(new { success = false, code = "SOURCE_INTEGRITY_FAILED", message = "保存的來源證據不一致，病例仍維持阻擋。" });
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            (error is NpgsqlException or TimeoutException or IOException or UnauthorizedAccessException or InvalidOperationException))
        {
            logger.LogWarning("MRN revalidation failed ({ErrorType})", error.GetType().Name);
            return StatusCode(503, new { success = false, code = "TEMPORARY_FAILURE", message = "重新驗證暫時無法完成；請以相同請求識別碼重試。" });
        }
    }

    [HttpPost("{id:long:min(1)}/resolve")]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    [ServiceFilter(typeof(UploadCsrfFilter))]
    [RequestSizeLimit(32768)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Resolve(string id, [FromBody] MrnCorrectionRequest request,
        [FromServices] MrnCorrectionService corrections, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (MedicalReviewerAuthorization.GetActor(User) is not { } actor)
            return User.Identity?.IsAuthenticated == true ? Forbid(AuthRegistration.Scheme) : Challenge(AuthRegistration.Scheme);
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var key) || key <= 0)
            return NotFound();
        try
        {
            return Ok(await corrections.SaveReviewerAsync(key, request,
                HttpContext.RequestServices.GetRequiredService<ReviewerCaseScope>(), actor, RequireCurrentSessionAsync, token));
        }
        catch (MrnCorrectionException error)
        {
            return StatusCode(error.StatusCode, new ExceptionOperationResponse(false, error.Message));
        }

        catch (Exception error) when (!token.IsCancellationRequested &&
            (error is InvalidDataException or System.Text.Json.JsonException or
                System.Security.Cryptography.CryptographicException))
        {
            return Conflict(new ExceptionOperationResponse(false, "來源或已保存修正版本不一致，請重新載入。"));
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            (error is NpgsqlException or TimeoutException or IOException or UnauthorizedAccessException or InvalidOperationException))
        {
            logger.LogWarning("MRN correction save failed ({ErrorType})", error.GetType().Name);
            return StatusCode(503, new ExceptionOperationResponse(false, "人工修正暫時無法保存，請稍後以相同請求識別碼重試。"));
        }

        async Task RequireCurrentSessionAsync()
        {
            if (!await AuthRegistration.RevalidateCurrentSessionAsync(HttpContext, User))
                throw AuthRegistration.IsAccountStoreUnavailable(HttpContext)
                    ? new MrnCorrectionException(503, "審核授權暫時無法驗證。")
                    : new MrnCorrectionException(401, "工作階段已失效，請重新登入。");
        }
    }

    [HttpGet("{id:long:min(1)}/evidence")]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetEvidence(string id, [FromServices] MrnEvidenceService evidence,
        [FromServices] ImagingAiDbContext database,
        CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (MedicalReviewerAuthorization.GetActor(User) is not { } actor) return Forbid(AuthRegistration.Scheme);
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var key) || key <= 0)
            return NotFound();
        try
        {
            var scope = HttpContext.RequestServices.GetRequiredService<ReviewerCaseScope>();
            var source = await evidence.FindReviewerSourceAsync(key, scope, actor, token);
            if (source is null) return NotFound();
            var result = await evidence.ReadReviewerEvidenceAsync(key, source, actor, token);
            if (result is null) return NotFound();
            var rejected = await AuditReviewerReadAsync(key, source, scope, actor, evidence, database,
                "VIEW_MRN_EVIDENCE", result.OcrAttemptId, token);
            return rejected ?? Ok(result);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            (error is IOException or InvalidDataException or UnauthorizedAccessException or
                System.Text.Json.JsonException or KeyNotFoundException or
                FormatException or System.Security.Cryptography.CryptographicException))
        {
            return Conflict(new { message = "來源證據不完整或版本已變更，請重新載入。" });
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            (error is NpgsqlException or TimeoutException or InvalidOperationException or DbUpdateException))
        {
            logger.LogWarning("MRN evidence query failed ({ErrorType})", error.GetType().Name);
            return StatusCode(503, new { message = "證據暫時無法讀取。" });
        }
    }

    [HttpGet("{id:long:min(1)}/original-file")]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    public async Task<IActionResult> GetOriginalFile(string id, [FromServices] MrnEvidenceService access,
        [FromServices] ImagingAiDbContext database,
        [FromServices] IWebHostEnvironment environment, CancellationToken token)
    {
        Response.Headers.CacheControl = "no-store";
        if (MedicalReviewerAuthorization.GetActor(User) is not { } actor) return Forbid(AuthRegistration.Scheme);
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var exceptionId) || exceptionId <= 0)
            return NotFound();

        FileStream? stream = null;
        try
        {
            var scope = HttpContext.RequestServices.GetRequiredService<ReviewerCaseScope>();
            var report = await access.FindReviewerSourceAsync(exceptionId, scope, actor, token);
            if (report is null) return NotFound();

            var root = Path.Combine(environment.ContentRootPath, "PrivateUploads");
            var path = MrnEvidenceService.OriginalPath(root, report.Storage);

            var extension = Path.GetExtension(path);
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 65536, useAsync: true);
            if (stream.Length > 20L * 1024 * 1024)
                return StatusCode(413);
            var header = new byte[8];
            var headerSize = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, token);
            if (!UploadController.IsValidFileSignature(header.AsSpan(0, headerSize), extension))
                return StatusCode(415);

            stream.Position = 0;
            var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
            if (!actualHash.Equals(report.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                return Conflict();
            stream.Position = 0;

            var rejected = await AuditReviewerReadAsync(exceptionId, report, scope, actor, access, database,
                "VIEW_UNREDACTED_ORIGINAL", null, token);
            if (rejected is not null) return rejected;

            Response.Headers.XFrameOptions = "SAMEORIGIN";
            Response.Headers.ContentSecurityPolicy = "frame-ancestors 'self'";
            Response.Headers.XContentTypeOptions = "nosniff";
            var contentType = extension switch
            {
                ".pdf" => "application/pdf",
                ".png" => "image/png",
                _ => "image/jpeg"
            };
            var result = File(stream, contentType);
            stream = null; // MVC owns the stream once audit persistence has succeeded.
            return result;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or InvalidDataException)
        {
            return NotFound();
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            (error is DbUpdateException or NpgsqlException or TimeoutException or IOException or
                UnauthorizedAccessException or InvalidOperationException))
        {
            logger.LogWarning("Original preview failed ({ErrorType})", error.GetType().Name);
            return StatusCode(503);
        }
        finally
        {
            if (stream is not null)
                await stream.DisposeAsync();
        }
    }

    private async Task<IActionResult?> AuditReviewerReadAsync(long exceptionId, MrnEvidenceService.ReviewerSource source,
        ReviewerCaseScope scope, MedicalReviewerAuthorization.Actor actor, MrnEvidenceService evidence,
        ImagingAiDbContext database, string action, Guid? attemptId, CancellationToken token)
    {
        if (!await AuthRegistration.RevalidateCurrentSessionAsync(HttpContext, User))
            return AuthRegistration.IsAccountStoreUnavailable(HttpContext)
                ? StatusCode(503, AuthRegistration.Problem(503, "account_store_unavailable"))
                : Challenge(AuthRegistration.Scheme);
        if (await evidence.FindReviewerSourceAsync(exceptionId, scope, actor, token) != source)
            return NotFound();

        database.AuditTrails.Add(new AuditTrail
        {
            ActorId = actor.UserId,
            ReportId = source.ReportId,
            Action = action,
            AfterJson = JsonSerializer.Serialize(new { exceptionId, attemptId, outcome = "authorized_before_transfer" })
        });
        await database.SaveChangesAsync(token);
        return null;
    }

    private async Task<IActionResult> QueryAsync(Func<Task<IActionResult>> query, CancellationToken token)
    {
        try { return await query(); }
        catch (Exception error) when (!token.IsCancellationRequested &&
            (error is NpgsqlException or TimeoutException or InvalidOperationException))
        {
            logger.LogWarning("Exception queue query failed ({ErrorType})", error.GetType().Name);
            return StatusCode(503, new { message = "異常資料暫時無法讀取，請稍後再試。" });
        }
    }
}
