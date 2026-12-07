
using System.Security.Cryptography;
using System.Globalization;
using ImagingAI.Api.Data;
using ImagingAI.Api.Auth;
using ImagingAI.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace ImagingAI.Api.Controllers;

[ApiController]
[Route("api/upload")]
public class UploadController(
    IWebHostEnvironment environment,
    ImagingAiDbContext database,
    IDataProtectionProvider dataProtection,
    ILogger<UploadController> logger) : ControllerBase
{
    private const long MaxFileSize = 20 * 1024 * 1024;
    internal static IReadOnlyList<string> ProvisionalReportTypes { get; } =
        ["心導管檢查報告", "心臟超音波報告", "電腦斷層（CT）檢查報告", "胸部 X 光檢查報告"];

    private static readonly HashSet<string> AllowedExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf",
            ".png",
            ".jpg",
            ".jpeg"
        };

    [HttpPost]
    [Authorize(Policy = MedicalReviewerAuthorization.PolicyName)]
    [ServiceFilter(typeof(UploadCsrfFilter))]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaxFileSize + 1024 * 1024)]
    public async Task<IActionResult> Upload(
        IFormFile file,
        [FromForm] string medicalRecordNumber,
        CancellationToken cancellationToken,
        [FromForm] string? reportType = null,
        [FromForm] bool confirmSyntheticCase = false,
        [FromForm] bool allowAiTransfer = false,
        [FromForm] bool allowTextFallback = false)
    {
        if (MedicalReviewerAuthorization.GetActor(User) is not { } actor)
            return Forbid(AuthRegistration.Scheme);
        var uploaderId = actor.UserId;
        var ai = HttpContext.RequestServices.GetService<AutoAiStore>();
        long authVersion = 0;
        if (confirmSyntheticCase || allowAiTransfer || allowTextFallback)
        {
            if (!confirmSyntheticCase || !allowAiTransfer || ai is null || !ai.Enabled || !AutoAiStore.ValidMode(ai.Mode))
                return BadRequest(new { message = "雲端 AI 未啟用或本次合成病例授權不完整。" });
            var sid = User.FindFirst(AuthRegistration.SessionClaim)?.Value;
            var session = HttpContext.RequestServices.GetRequiredService<AuthSessionStore>().FindSession(sid);
            if (session is null || session.UserId != uploaderId) return Challenge(AuthRegistration.Scheme);
            authVersion = session.OtpBinding.AuthVersion;
        }

        if (string.IsNullOrWhiteSpace(medicalRecordNumber))
        {
            return BadRequest(new
            {
                message = "請輸入病歷號碼 MRN"
            });
        }

        var mrn = medicalRecordNumber.Trim();
        if (!MrnFormat.IsValid(mrn))
            return BadRequest(new { message = "病歷號須為 1～50 字元，首字須為字母或數字，其餘只允許字母、數字及 . _ / -" });

        var requestedType = string.IsNullOrWhiteSpace(reportType) ? "自動辨識" : reportType.Trim();
        if (requestedType.Length > 50 || requestedType.Any(char.IsControl))
            return BadRequest(new { message = "報告類型格式不符" });

        if (file == null || file.Length == 0)
        {
            return BadRequest(new
            {
                message = "請選擇 PDF、PNG、JPG 或 JPEG 檔案"
            });
        }

        if (file.Length > MaxFileSize)
        {
            return BadRequest(new
            {
                message = "檔案不可超過 20 MB"
            });
        }

        string extension =
            Path.GetExtension(file.FileName).ToLowerInvariant();

        if (!AllowedExtensions.Contains(extension))
        {
            return BadRequest(new
            {
                message = "目前只接受 PDF、PNG、JPG、JPEG 檔案"
            });
        }

        // 建立不對外公開的檔案儲存位置
        string uploadFolder = Path.Combine(
            environment.ContentRootPath,
            "PrivateUploads");

        // 使用 GUID 並保留已驗證的副檔名。
        string storedFileName =
            $"{Guid.NewGuid():N}{extension}";

        string filePath = Path.Combine(
            uploadFolder,
            storedFileName);

        string? metadataPath = null;
        bool ownsFile = false;
        bool preserveFiles = false;

        try
        {
            Directory.CreateDirectory(uploadFolder);
            await using (var stream = new FileStream(
                filePath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                useAsync: true))
            {
                ownsFile = true;
                await file.CopyToAsync(
                    stream,
                    cancellationToken);
            }

            // 檢查檔案標頭是否符合副檔名
            byte[] header = new byte[8];

            int read;

            await using (var stream =
                System.IO.File.OpenRead(filePath))
            {
                read = await stream.ReadAtLeastAsync(
                    header, header.Length, false, cancellationToken);
            }

            if (!IsValidFileSignature(
                header.AsSpan(0, read),
                extension))
            {
                return BadRequest(new
                {
                    message = "檔案內容與副檔名不符，或檔案格式不正確"
                });
            }

            // 計算 SHA-256
            string sha256;

            await using (var stream =
                System.IO.File.OpenRead(filePath))
            {
                byte[] hash = await SHA256.HashDataAsync(
                    stream,
                    cancellationToken);

                sha256 = Convert.ToHexString(hash);
            }

            var connection = (NpgsqlConnection)database.Database.GetDbConnection();
            await database.Database.OpenConnectionAsync(cancellationToken);
            await using var transaction = await database.Database.BeginTransactionAsync(
                System.Data.IsolationLevel.ReadCommitted, cancellationToken);
            var pgTransaction = (NpgsqlTransaction)transaction.GetDbTransaction();

            NpgsqlCommand Command(string sql) => new(sql, connection, pgTransaction);

            // A transaction-scoped lock serializes submissions for the same file.
            await using (var dedupLock = Command("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))"))
            {
                dedupLock.Parameters.AddWithValue("key", FormattableString.Invariant($"reviewer-upload:{uploaderId}:{sha256}"));
                await dedupLock.ExecuteNonQueryAsync(cancellationToken);
            }

            if (!await AuthRegistration.RevalidateCurrentSessionAsync(HttpContext, User))
                return AuthRegistration.IsAccountStoreUnavailable(HttpContext)
                    ? StatusCode(503, AuthRegistration.Problem(503, "account_store_unavailable"))
                    : Challenge(AuthRegistration.Scheme);

            var protector = dataProtection.CreateProtector("ImagingAI.Upload.Mrn.v1");
            string MetadataPath(long id) => Path.Combine(
                uploadFolder, id.ToString(CultureInfo.InvariantCulture) + ".mrn.protected");

            long? previousId = null;
            string? previousStatus = null;
            await using (var duplicate = Command("""
                SELECT report_id, processing_status FROM clinical.clinical_report
                WHERE uploaded_by = @actor AND sha256_hash = @hash AND NOT is_deleted
                ORDER BY report_id LIMIT 1
                """))
            {
                duplicate.Parameters.AddWithValue("actor", uploaderId);
                duplicate.Parameters.AddWithValue("hash", sha256);
                await using var reader = await duplicate.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    previousId = reader.GetInt64(0);
                    previousStatus = reader.GetString(1);
                }
            }

            if (previousId is long duplicateId)
            {
                var existingPath = MetadataPath(duplicateId);
                if (!System.IO.File.Exists(existingPath))
                    return Conflict(new { conflictCode = "MRN_LINK_MISSING", message = "相同檔案的病歷關聯需確認" });

                if (!string.Equals(mrn, protector.Unprotect(
                        await System.IO.File.ReadAllTextAsync(existingPath, cancellationToken)),
                        StringComparison.Ordinal))
                {
                    return Conflict(new { conflictCode = "MRN_MISMATCH", message = "相同檔案的病歷號不符" });
                }

                return Accepted(Result(duplicateId, previousStatus!, true, file.Length, extension));
            }

            // Auto-detection and the existing UI label are provisional text values.
            // Explicit report-type codes must resolve to an active catalog entry.
            long? reportTypeId = null;
            if (requestedType != "自動辨識" && !ProvisionalReportTypes.Contains(requestedType, StringComparer.Ordinal))
            {
                await using var type = Command("""
                    SELECT report_type_id FROM clinical.report_type WHERE type_code = @code AND is_active
                    """);
                type.Parameters.AddWithValue("code", requestedType);
                reportTypeId = (long?)await type.ExecuteScalarAsync(cancellationToken);
                if (reportTypeId is null)
                    return BadRequest(new { message = "報告類型不存在或未啟用" });
            }

            long reportId;
            await using (var insert = Command("""
                INSERT INTO clinical.clinical_report (
                    uploaded_by, report_type, report_type_id, file_name, sha256_hash, storage_uri, processing_status
                ) VALUES (@actor, @type, @typeId, @fileName, @hash, @storage, 'UPLOADED')
                RETURNING report_id
                """))
            {
                insert.Parameters.AddWithValue("actor", uploaderId);
                insert.Parameters.AddWithValue("type", requestedType);
                insert.Parameters.AddWithValue("typeId", NpgsqlTypes.NpgsqlDbType.Bigint,
                    (object?)reportTypeId ?? DBNull.Value);
                insert.Parameters.AddWithValue("fileName", storedFileName);
                insert.Parameters.AddWithValue("hash", sha256);
                insert.Parameters.AddWithValue("storage", $"PrivateUploads/{storedFileName}");
                reportId = (long)(await insert.ExecuteScalarAsync(cancellationToken))!;
            }

            await using (var log = Command("""
                INSERT INTO system.processing_log (report_id, status)
                VALUES (@id, 'UPLOADED') RETURNING processing_log_id
                """))
            {
                log.Parameters.AddWithValue("id", reportId);
                await log.ExecuteScalarAsync(cancellationToken);
            }

            if (allowAiTransfer && ai is not null)
            {
                await using var consent = Command("""
                    INSERT INTO system.processing_log (report_id, status, error_message)
                    VALUES (@id, @status, @consent)
                    """);
                consent.Parameters.AddWithValue("id", reportId);
                consent.Parameters.AddWithValue("status", AutoAiStore.ConsentStatus);
                consent.Parameters.AddWithValue("consent", ai.ProtectIntent(reportId, uploaderId, authVersion, sha256,
                    allowTextFallback));
                await consent.ExecuteNonQueryAsync(cancellationToken);
                await using var audit = Command("""
                    INSERT INTO system.audit_trail (report_id, actor_id, action, after_json)
                    VALUES (@report, @actor, 'AI_SYNTHETIC_CONSENT', @details)
                    """);
                audit.Parameters.AddWithValue("report", reportId);
                audit.Parameters.AddWithValue("actor", uploaderId);
                audit.Parameters.AddWithValue("details", System.Text.Json.JsonSerializer.Serialize(new
                {
                    synthetic = true, transfer = true, mode = ai.Mode, allowTextFallback
                }));
                await audit.ExecuteNonQueryAsync(cancellationToken);
            }

            var protectedMrn = protector.Protect(mrn);
            var path = MetadataPath(reportId);
            await using (var metadata = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            {
                metadataPath = path;
                await metadata.WriteAsync(System.Text.Encoding.UTF8.GetBytes(protectedMrn), cancellationToken);
            }

            // A lost commit acknowledgment can leave the outcome unknown.
            // Keep the files in that case so a committed case can still be processed.
            cancellationToken.ThrowIfCancellationRequested();
            preserveFiles = true;
            await transaction.CommitAsync(CancellationToken.None);
            return Accepted(Result(reportId, "UPLOADED", false, file.Length, extension));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (PostgresException exception)
        {
            // PostgreSQL explicitly rejected the operation or commit.
            preserveFiles = false;
            logger.LogWarning("Upload database operation rejected ({SqlState})", exception.SqlState);
            return StatusCode(503, new { message = "無法建立病例紀錄" });
        }
        catch (Exception exception) when (exception is NpgsqlException or IOException or
            UnauthorizedAccessException or CryptographicException or TimeoutException)
        {
            logger.LogWarning("Upload failed ({ErrorType}, preserveFiles: {PreserveFiles})",
                exception.GetType().Name, preserveFiles);
            return StatusCode(503, new { message = "無法儲存病例" });
        }
        finally
        {
            if (!preserveFiles)
            {
                if (metadataPath is not null)
                    DeleteUncommittedFile(metadataPath);
                if (ownsFile)
                    DeleteUncommittedFile(filePath);
            }
        }
    }

    private static object Result(long reportId, string processingStatus, bool duplicate, long fileSize,
        string extension) => new
    {
        status = "Success",
        caseId = reportId.ToString(CultureInfo.InvariantCulture),
        processingStatus,
        duplicate,
        fileSize,
        fileName = $"病例-{reportId}{extension}"
    };

    private void DeleteUncommittedFile(string path)
    {
        try
        {
            System.IO.File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not clean up an uncommitted upload ({ErrorType})",
                exception.GetType().Name);
        }
    }

    // 驗證 PDF、PNG、JPG、JPEG 的檔案標頭
    internal static bool IsValidFileSignature(
        ReadOnlySpan<byte> header,
        string extension)
    {
        return extension switch
        {
            ".pdf" =>
                header.Length >= 5 &&
                header[..5].SequenceEqual(
                    new byte[]
                    {
                        0x25, 0x50, 0x44, 0x46, 0x2D
                    }),

            ".png" =>
                header.Length >= 8 &&
                header[..8].SequenceEqual(
                    new byte[]
                    {
                        0x89, 0x50, 0x4E, 0x47,
                        0x0D, 0x0A, 0x1A, 0x0A
                    }),

            ".jpg" or ".jpeg" =>
                header.Length >= 3 &&
                header[..3].SequenceEqual(
                    new byte[]
                    {
                        0xFF, 0xD8, 0xFF
                    }),

            _ => false
        };
    }
}

internal sealed class UploadCsrfFilter(ReviewerSessionAntiforgery csrf) : IAsyncResourceFilter
{
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        if (!await csrf.ValidateAsync(context.HttpContext))
        {
            context.Result = new ObjectResult(AuthRegistration.Problem(403, "invalid_csrf")) { StatusCode = 403 };
            return;
        }

        await next();
    }
}
