using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

public sealed record PaddlePageExtractionResult(
    bool Success,
    string Text,
    List<List<string>> TableRows,
    float AverageConfidence,
    string ExtractionType,
    string? Message = null,
    List<MergedCellRange>? MergedRanges = null,
    List<string>? VerificationWarnings = null,
    List<string>? HeaderHierarchyPaths = null,
    string? DebugOverlayFileName = null);

public interface IPaddleLocalService
{
    Task<PaddlePageExtractionResult> ExtractPageAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        CancellationToken cancellationToken = default);

    Task<PaddlePageExtractionResult> ExtractPageAsync(
        string pdfFilePath,
        int zeroBasedPageIndex,
        string? debugOverlayOutputPath,
        CancellationToken cancellationToken = default) =>
        ExtractPageAsync(pdfFilePath, zeroBasedPageIndex, cancellationToken);
}
