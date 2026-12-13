using System.ComponentModel.DataAnnotations;

namespace PdfSolverMvc.Models;

public enum CorrectionRuleType
{
    ReplaceText = 0,
    RenameHeader = 1,
    ForcePlain = 2,
    ForceStrike = 3,
    DeletedRowKeyword = 4,
    MoveRowUp = 5,
    MoveRowDown = 6,
    MoveColumnLeft = 7,
    MoveColumnRight = 8,
    MoveCellUp = 9,
    MoveCellDown = 10,
    MoveCellLeft = 11,
    MoveCellRight = 12,
    MergeCells = 13,
    CenterAlignRow = 14,
    CenterAlignColumn = 15,
    MergeAndCenterBlock = 16
}

public class CorrectionRule
{
    public int Id { get; set; }

    public CorrectionRuleType RuleType { get; set; } = CorrectionRuleType.ReplaceText;

    [MaxLength(200)]
    public string? ColumnFilter { get; set; }

    [Required]
    [MaxLength(500)]
    public string FindText { get; set; } = string.Empty;

    [MaxLength(500)]
    public string? ReplaceWith { get; set; }

    public bool Enabled { get; set; } = true;

    public bool IsAutoLearned { get; set; }

    public int HitCount { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime? LastAppliedAtUtc { get; set; }
}
