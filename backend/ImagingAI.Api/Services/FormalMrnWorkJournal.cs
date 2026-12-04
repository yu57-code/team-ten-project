using Npgsql;

namespace ImagingAI.Api.Services;

// A file only becomes authoritative after its journal row has committed.
internal sealed class FormalMrnWorkJournal(ProtectedFormalMrnWorkStore store)
{
    private const string EventPrefix = "FORMAL_";

    internal async Task<long> AppendAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        FormalMrnWorkEvent entry, CancellationToken token)
    {
        var status = DatabaseStatus(entry.Status);
        var reference = await store.WriteAsync(entry, token);
        await using var command = new NpgsqlCommand("""
            INSERT INTO system.processing_log (report_id, status, model_version, error_message)
            VALUES (@report, @status, @reference, NULL)
            RETURNING processing_log_id
            """, connection, transaction);
        command.Parameters.AddWithValue("report", entry.Work.ReportId);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("reference", reference);
        return await command.ExecuteScalarAsync(token) is long id && id > 0
            ? id
            : throw new InvalidDataException("FORMAL_MRN_JOURNAL_INSERT_FAILED");
    }

    internal async Task<FormalMrnWorkEvent> ReadAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long eventId, long reportId, long exceptionId, Guid jobId,
        int correctionVersion, string status, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT model_version FROM system.processing_log
            WHERE processing_log_id=@event AND report_id=@report AND status=@status
              AND error_message IS NULL
            """, connection, transaction);
        command.Parameters.AddWithValue("event", eventId);
        command.Parameters.AddWithValue("report", reportId);
        command.Parameters.AddWithValue("status", DatabaseStatus(status));
        if (await command.ExecuteScalarAsync(token) is not string reference)
            throw new InvalidDataException("FORMAL_MRN_JOURNAL_EVENT_NOT_FOUND");
        return await store.ReadAsync(reportId, exceptionId, jobId, correctionVersion, status, reference, token);
    }

    private static string DatabaseStatus(string status) => status switch
    {
        "MRN_QUEUED" or "MRN_RESUME_STARTED" or "MRN_RESUME_RETRY" or "MRN_RESUME_FAILED" or
        "MRN_RESUME_BLOCKED" or "MRN_RESUME_STOPPED" or "MRN_RESUME_REATTEMPT" or
        "MRN_RESUME_PUBLISHED" => EventPrefix + status,
        _ => throw new InvalidDataException("FORMAL_MRN_JOURNAL_UNKNOWN_STATUS")
    };

    internal async Task<IReadOnlyList<ImagingAI.Api.Models.MrnResumeRun>> ReadRunsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long queueId, ImagingAI.Api.Models.MrnResumeWork work, CancellationToken token)
    {
        var references = new List<(long Id, string Status)>();
        await using (var command = new NpgsqlCommand("""
            SELECT processing_log_id, status FROM system.processing_log
            WHERE report_id=@report AND processing_log_id>@queue
              AND left(status, 11)='FORMAL_MRN_'
            ORDER BY processing_log_id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("report", work.ReportId);
            command.Parameters.AddWithValue("queue", queueId);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var status = reader.GetString(1)[EventPrefix.Length..];
                if (status == "MRN_QUEUED") break;
                references.Add((reader.GetInt64(0), status));
            }
        }
        var runs = new List<ImagingAI.Api.Models.MrnResumeRun>();
        foreach (var (id, status) in references)
        {
            var entry = await ReadAsync(connection, transaction, id, work.ReportId, work.ExceptionId,
                work.JobId, work.CorrectionVersion, status, token);
            if (entry.Work with { Files = work.Files } != work || !entry.Work.Files.SequenceEqual(work.Files))
                throw new InvalidDataException();
            runs.Add(entry.Run ?? throw new InvalidDataException());
        }
        return runs;
    }
}
