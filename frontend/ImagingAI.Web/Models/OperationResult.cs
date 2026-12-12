namespace ImagingAI.Web.Models;

public sealed record ReviewApprovalBlock(string Code, string Message, string? FieldKey, string? RowKey, string? Item);

/// <summary>一般操作（送出審核、處理異常…）的結果。</summary>
public sealed record OperationResult(bool Succeeded, string Message)
{
    public int? DraftVersion { get; init; }
    public IReadOnlyList<ReviewApprovalBlock> ApprovalBlocks { get; init; } = [];

    public static OperationResult Ok(string message) => new(true, message);

    public static OperationResult Fail(string message) => new(false, message);
}
