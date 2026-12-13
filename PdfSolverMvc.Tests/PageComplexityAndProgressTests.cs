using PdfSolverMvc.Models;
using PdfSolverMvc.Services;
using Xunit;

namespace PdfSolverMvc.Tests;

public class PageComplexityAndProgressTests
{
    [Fact]
    public void ApplyAccuracy_ReportsSourceWordCoverageAndLeavesScannedPagesUnmeasured()
    {
        var digitalPage = new PdfPageContent { TableRows = new() { new() { "pump", "seal" } } };

        PdfPageAccuracyEstimator.Apply(digitalPage, new[] { "pump", "seal", "model" });

        Assert.True(digitalPage.GroundTruthAvailable);
        Assert.Equal(66.7, digitalPage.WordAccuracy);
        Assert.Contains("not human-verified", digitalPage.AccuracyStatus);

        var scannedPage = new PdfPageContent();
        PdfPageAccuracyEstimator.Apply(scannedPage, Array.Empty<string>());

        Assert.False(scannedPage.GroundTruthAvailable);
        Assert.Null(scannedPage.WordAccuracy);
        Assert.Contains("Not measurable", scannedPage.AccuracyStatus);
    }

    [Fact]
    public void UpdateProgress_TracksCurrentStageAndRouteAlongsidePage()
    {
        var tracker = new ExtractionProgressTracker();
        var jobId = tracker.CreateJob("document.pdf", 4);

        tracker.UpdateProgress(jobId, 2, 4, "Checking page layout and marks", "Digital text → PdfPig → Page Grid");

        var progress = tracker.GetProgress(jobId);
        Assert.NotNull(progress);
        Assert.Equal(2, progress.CurrentPage);
        Assert.Equal("Checking page layout and marks", progress.Stage);
        Assert.Equal("Digital text → PdfPig → Page Grid", progress.PageRoute);
    }
}
