using System.Text;
using System.Text.RegularExpressions;
using OpenCvSharp;
using PDFtoImage;
using SkiaSharp;
using Sdcb.PaddleOCR;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

/// <summary>
/// High-precision panel-based OCR + vector-grid extractor for large engineering CAD drawings
/// (e.g., A1/A0 General Arrangement sheets with perimeter BOMs, Tie-In tables, General Notes,
/// Revision history, Title blocks, and a central 2D schematic canvas).
/// </summary>
internal static class CadDrawingOcrExtractor
{
    internal sealed record HSeg(double Y, double Left, double Right);
    internal sealed record VSeg(double X, double Bottom, double Top);

    internal sealed record CadCellDebugInfo(
        string PanelName,
        int Row,
        int Col,
        int RowSpan,
        int ColSpan,
        string Text,
        float Confidence,
        string OcrBboxPdf,
        string CellBboxPdf,
        bool WasReOcred,
        bool HasWarning,
        string? WarningReason);

    internal sealed record CadHeaderPath(int ColIndex, string FullPath, string LeafHeader);

    internal sealed record CadDrawingDiagnostics(
        List<CadCellDebugInfo> CellTraces,
        List<CadHeaderPath> HeaderHierarchy,
        List<string> VerificationWarnings,
        string? DebugOverlayFileName);

    private sealed record PdfWordRect(
        double Left,
        double Right,
        double Bottom,
        double Top,
        string Text,
        bool IsStruck,
        float Confidence);

    private sealed class SubTableCellBox
    {
        public int Row { get; set; }
        public int Col { get; set; }
        public int RowSpan { get; set; } = 1;
        public int ColSpan { get; set; } = 1;
        public double Left { get; set; }
        public double Right { get; set; }
        public double Bottom { get; set; }
        public double Top { get; set; }
        public bool Absorbed { get; set; }
        public List<PdfWordRect> Words { get; } = new();
        public string Text { get; set; } = string.Empty;
        public float MinConfidence { get; set; } = 1f;
        public bool WasReOcred { get; set; }
        public bool HasWarning { get; set; }
        public string? WarningReason { get; set; }
    }

    private static readonly Regex NumberedNoteStartRegex = new(
        @"^(?:\d{1,2}\s*[\.\)]|LEGENDS\s*:|HOLD\s+LIST\s*:|NOTE[S]?\s*:)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static bool IsLargeCadSheet(Page page)
    {
        if (page.Width <= 0 || page.Height <= 0) return false;
        bool isLargeFormat = Math.Max(page.Width, page.Height) >= 1100.0 && Math.Min(page.Width, page.Height) >= 700.0;
        if (!isLargeFormat) return false;

        int pathCount = page.Paths?.Count ?? 0;
        return pathCount >= 400;
    }

    internal static bool TryExtractCadDrawing(
        string pdfFilePath,
        int zeroBasedPageIndex,
        Page page,
        PaddleOcrAll ocrEngine,
        ILogger logger,
        out List<List<string>> tableRows,
        out List<MergedCellRange> mergedRanges,
        out float avgConfidence,
        out string notes)
    {
        return TryExtractCadDrawing(
            pdfFilePath, zeroBasedPageIndex, page, ocrEngine, logger,
            debugOverlayOutputPath: null,
            out tableRows, out mergedRanges, out avgConfidence, out notes, out _);
    }

    internal static bool TryExtractCadDrawing(
        string pdfFilePath,
        int zeroBasedPageIndex,
        Page page,
        PaddleOcrAll ocrEngine,
        ILogger logger,
        string? debugOverlayOutputPath,
        out List<List<string>> tableRows,
        out List<MergedCellRange> mergedRanges,
        out float avgConfidence,
        out string notes,
        out CadDrawingDiagnostics? diagnostics)
    {
        tableRows = new List<List<string>>();
        mergedRanges = new List<MergedCellRange>();
        avgConfidence = 0f;
        notes = string.Empty;
        diagnostics = null;

        var cellTraces = new List<CadCellDebugInfo>();
        var headerHierarchy = new List<CadHeaderPath>();
        var verificationWarnings = new List<string>();
        var overlayWords = new List<(PdfWordRect Word, int Row, int Col, bool Warn)>();
        var overlayCells = new List<(double L, double R, double B, double T, int Row, int Col, int RowSpan, int ColSpan)>();

        try
        {
            CollectVectorLineSegments(page, out var hSegs, out var vSegs);
            if (hSegs.Count < 15 || vSegs.Count < 15)
            {
                return false;
            }

            // 1. Identify inner drawing sheet boundary (excludes outer CAD frame letters A..H and numbers 1..16)
            var (inL, inR, inB, inT) = DetectInnerSheetBounds(page, hSegs, vSegs);
            double frameW = inR - inL;
            double frameH = inT - inB;
            if (frameW < 400 || frameH < 300)
            {
                return false;
            }

            // Filter segments cleanly inside inner sheet frame
            var innerH = hSegs.Where(h => h.Left < inR - 5 && h.Right > inL + 5 && h.Y >= inB + 2 && h.Y <= inT - 2).ToList();
            var innerV = vSegs.Where(v => v.Bottom < inT - 5 && v.Top > inB + 5 && v.X >= inL + 2 && v.X <= inR - 2).ToList();

            // 2. Locate main horizontal divider separating upper CAD zone from lower BOM/Title strip
            double bottomBandTopY = DetectBottomTableBandTopY(innerH, inL, inR, inB, inT, frameW, frameH);
            if (bottomBandTopY <= inB + 60 || bottomBandTopY >= inT - 60)
            {
                return false;
            }

            // 3. Locate upper-left table boundary and upper-right notes boundary flanking the 2D schematic canvas
            double? leftPanelMaxX = DetectLeftTableRightWall(innerH, innerV, bottomBandTopY, inT, inL, frameW);
            double? rightPanelMinX = DetectUpperVerticalDivider(innerV, bottomBandTopY, inT, inL + frameW * 0.62, inR - frameW * 0.12);

            // Render the page once at crisp ~132 DPI (max ~4400px) so cropped panel OCR runs fast (~15-25s) on CPU
            double targetDpi = Math.Clamp(4400.0 * 72.0 / Math.Max(page.Width, page.Height), 110.0, 145.0);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var pdfStream = File.OpenRead(pdfFilePath);
#pragma warning disable CA1416
            using var fullBitmap = Conversion.ToImage(pdfStream, page: new Index(zeroBasedPageIndex), options: new RenderOptions(Dpi: (int)Math.Round(targetDpi)));
#pragma warning restore CA1416
            if (fullBitmap.Width <= 0 || fullBitmap.Height <= 0)
            {
                return false;
            }

            var allConfs = new List<float>();

            // 4. Extract Upper-Left Tables (e.g. TIE IN DETAILS + Cable Tray)
            var upperLeftRows = new List<List<string>>();
            var upperLeftMerges = new List<MergedCellRange>();
            if (leftPanelMaxX.HasValue && leftPanelMaxX.Value > inL + 60)
            {
                var ulWords = OcrCropRegion(
                    fullBitmap, page, ocrEngine,
                    inL, leftPanelMaxX.Value, bottomBandTopY, inT,
                    allConfs, insetLeftPt: 1.0, insetRightPt: 1.0);

                var ulH = innerH.Where(h => h.Left < leftPanelMaxX.Value + 4 && h.Right > inL - 4 && h.Y > bottomBandTopY + 2 && h.Y < inT - 2).ToList();
                var ulV = innerV.Where(v => v.X >= inL - 2 && v.X <= leftPanelMaxX.Value + 2 && v.Top > bottomBandTopY + 2).ToList();

                ExtractStackedBorderedSubTables(
                    "UpperLeft",
                    ulWords, ulH, ulV, inL, leftPanelMaxX.Value, bottomBandTopY, inT,
                    fullBitmap, page, ocrEngine, logger,
                    upperLeftRows, upperLeftMerges,
                    cellTraces, headerHierarchy, verificationWarnings, overlayWords, overlayCells,
                    isBottomPanel: false);
            }

            // 5. Extract Upper-Right Notes Block (e.g. GENERAL NOTES:-, LEGENDS, HOLD LIST)
            var upperRightRows = new List<List<string>>();
            if (rightPanelMinX.HasValue && rightPanelMinX.Value < inR - 60)
            {
                var urWords = OcrCropRegion(
                    fullBitmap, page, ocrEngine,
                    rightPanelMinX.Value, inR, bottomBandTopY, inT,
                    allConfs, insetLeftPt: -2.0, insetRightPt: 1.0, lightProseCrop: true);

                ExtractNotesPanel(urWords, rightPanelMinX.Value, inR, upperRightRows);
                foreach (var w in urWords)
                {
                    bool lowConf = w.Confidence < 0.85f;
                    overlayWords.Add((w, -1, -1, lowConf));
                    if (lowConf)
                    {
                        verificationWarnings.Add($"GeneralNotes OCR '{w.Text}' low confidence ({w.Confidence:P0}).");
                    }
                }
            }

            // 6. Extract Bottom Strip Panels (e.g. BOM Left | BOM Right | Revision + Title Block)
            var bottomDividers = DetectBottomVerticalDividers(innerH, innerV, inB, bottomBandTopY, inL, inR, frameW);
            var bottomSegments = new List<(double X0, double X1)>();
            double cursorX = inL;
            foreach (var divX in bottomDividers)
            {
                if (divX - cursorX >= 80.0)
                {
                    bottomSegments.Add((cursorX, divX));
                    cursorX = divX;
                }
            }
            if (inR - cursorX >= 80.0)
            {
                bottomSegments.Add((cursorX, inR));
            }

            var bottomPanelTables = new List<(List<List<string>> Rows, List<MergedCellRange> Merges)>();
            int bIdx = 0;
            foreach (var (segX0, segX1) in bottomSegments)
            {
                bIdx++;
                var panelWords = OcrCropRegion(
                    fullBitmap, page, ocrEngine,
                    segX0, segX1, inB, bottomBandTopY,
                    allConfs);

                var pH = innerH.Where(h => h.Right > segX0 + 4 && h.Left < segX1 - 4 && h.Y <= bottomBandTopY + 2 && h.Y >= inB - 2).ToList();
                var pV = innerV.Where(v => v.X >= segX0 - 2 && v.X <= segX1 + 2 && v.Bottom < bottomBandTopY - 2 && v.Top > inB + 2).ToList();

                var pRows = new List<List<string>>();
                var pMerges = new List<MergedCellRange>();
                ExtractStackedBorderedSubTables(
                    $"BottomPanel{bIdx}",
                    panelWords, pH, pV, segX0, segX1, inB, bottomBandTopY,
                    fullBitmap, page, ocrEngine, logger,
                    pRows, pMerges,
                    cellTraces, headerHierarchy, verificationWarnings, overlayWords, overlayCells,
                    isBottomPanel: true);

                if (pRows.Count > 0)
                {
                    bottomPanelTables.Add((pRows, pMerges));
                }
            }

            if (upperLeftRows.Count == 0 && upperRightRows.Count == 0 && bottomPanelTables.Count == 0)
            {
                return false;
            }

            // 7. Assemble unified clean spreadsheet matching engineering BOM + Notes + Title block layout
            AssembleCombinedCadSheet(
                upperLeftRows, upperLeftMerges,
                upperRightRows,
                bottomPanelTables,
                out tableRows,
                out mergedRanges);

            if (tableRows.Count == 0)
            {
                return false;
            }

            string? savedOverlayName = null;
            if (!string.IsNullOrWhiteSpace(debugOverlayOutputPath))
            {
                savedOverlayName = RenderMappingDebugOverlay(
                    fullBitmap, page, overlayCells, overlayWords, debugOverlayOutputPath, logger);
            }

            diagnostics = new CadDrawingDiagnostics(cellTraces, headerHierarchy, verificationWarnings, savedOverlayName);

            avgConfidence = allConfs.Count > 0 ? allConfs.Average() : 0f;
            int totalCols = tableRows.Max(r => r.Count);
            var hierarchyTag = headerHierarchy.Count > 0 ? $" HeaderPaths={headerHierarchy.Count}." : string.Empty;
            var warnTag = verificationWarnings.Count > 0 ? $" VerificationWarnings={verificationWarnings.Count}." : string.Empty;
            notes = $"CAD Multi-Panel Vector-Boxed OCR ({bottomPanelTables.Count + (upperLeftRows.Count > 0 ? 1 : 0) + (upperRightRows.Count > 0 ? 1 : 0)} panels, {tableRows.Count} rows x {totalCols} cols, {sw.Elapsed.TotalSeconds:F1}s, Conf={avgConfidence:P0}).{hierarchyTag}{warnTag} Excluded outer frame grid & schematic noise.";
            return true;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "CAD drawing panel extractor fallback on page {Page}", zeroBasedPageIndex + 1);
            return false;
        }
    }

    private static void CollectVectorLineSegments(Page page, out List<HSeg> hSegs, out List<VSeg> vSegs)
    {
        hSegs = new List<HSeg>();
        vSegs = new List<VSeg>();
        if (page.Paths == null) return;

        foreach (var path in page.Paths)
        {
            foreach (var subpath in path)
            {
                foreach (var cmd in subpath.Commands)
                {
                    if (cmd is not PdfSubpath.Line line) continue;
                    double dx = Math.Abs(line.To.X - line.From.X);
                    double dy = Math.Abs(line.To.Y - line.From.Y);
                    if (dy <= 1.2 && dx >= 10.0)
                    {
                        hSegs.Add(new HSeg((line.From.Y + line.To.Y) / 2.0, Math.Min(line.From.X, line.To.X), Math.Max(line.From.X, line.To.X)));
                    }
                    else if (dx <= 1.2 && dy >= 8.0)
                    {
                        vSegs.Add(new VSeg((line.From.X + line.To.X) / 2.0, Math.Min(line.From.Y, line.To.Y), Math.Max(line.From.Y, line.To.Y)));
                    }
                }
            }

            var br = path.GetBoundingRectangle();
            if (br != null)
            {
                var r = br.Value;
                if (r.Height <= 2.2 && r.Width >= 12.0)
                {
                    hSegs.Add(new HSeg((r.Bottom + r.Top) / 2.0, r.Left, r.Right));
                }
                else if (r.Width <= 2.2 && r.Height >= 10.0)
                {
                    vSegs.Add(new VSeg((r.Left + r.Right) / 2.0, r.Bottom, r.Top));
                }
            }
        }
    }

    private static (double InL, double InR, double InB, double InT) DetectInnerSheetBounds(Page page, List<HSeg> hSegs, List<VSeg> vSegs)
    {
        double w = page.Width;
        double h = page.Height;

        var innerH = hSegs.Where(s => s.Right - s.Left >= w * 0.72).ToList();
        var innerV = vSegs.Where(s => s.Top - s.Bottom >= h * 0.72).ToList();

        double inL = innerV.Where(v => v.X >= w * 0.012 && v.X <= w * 0.06).Select(v => v.X).DefaultIfEmpty(w * 0.022).Max();
        double inR = innerV.Where(v => v.X <= w * 0.988 && v.X >= w * 0.94).Select(v => v.X).DefaultIfEmpty(w * 0.978).Min();
        double inB = innerH.Where(s => s.Y >= h * 0.012 && s.Y <= h * 0.07).Select(s => s.Y).DefaultIfEmpty(h * 0.03).Max();
        double inT = innerH.Where(s => s.Y <= h * 0.988 && s.Y >= h * 0.93).Select(s => s.Y).DefaultIfEmpty(h * 0.97).Min();

        return (inL, inR, inB, inT);
    }

    private static double DetectBottomTableBandTopY(
        List<HSeg> innerH,
        double inL, double inR, double inB, double inT,
        double frameW, double frameH)
    {
        double minY = inB + frameH * 0.14;
        double maxY = inB + frameH * 0.56;

        // Group horizontal segments by Y (2pt bucket) to measure total covered width along X
        var candidates = innerH
            .Where(s => s.Y >= minY && s.Y <= maxY && (s.Right - s.Left) >= frameW * 0.12)
            .GroupBy(s => Math.Round(s.Y / 3.0) * 3.0)
            .Select(g =>
            {
                double mergedSpan = MergeSpanLength(g.Select(s => (s.Left, s.Right)));
                return (Y: g.Average(s => s.Y), Span: mergedSpan);
            })
            .Where(x => x.Span >= frameW * 0.50)
            .OrderByDescending(x => x.Span)
            .ToList();

        if (candidates.Count > 0)
        {
            // Prefer the highest spanning line (top boundary of BOM/Title band) among top candidates
            double bestSpan = candidates[0].Span;
            return candidates
                .Where(c => c.Span >= bestSpan * 0.85)
                .Max(c => c.Y);
        }

        return inB + frameH * 0.34;
    }

    private static double? DetectLeftTableRightWall(
        List<HSeg> innerH,
        List<VSeg> innerV,
        double minY, double maxY,
        double inL,
        double frameW)
    {
        double bandH = maxY - minY;
        double minX = inL + frameW * 0.16;
        double maxX = inL + frameW * 0.42;

        // Horizontal table borders starting near inL tell us exact right extent of left tables (e.g. TIE IN DETAILS)
        var tableRightEdges = innerH
            .Where(h => h.Y > minY + 40 && h.Y < maxY - 2 && h.Left <= inL + frameW * 0.06 && h.Right >= minX && h.Right <= maxX)
            .Select(h => h.Right)
            .ToList();
        if (tableRightEdges.Count >= 4)
        {
            double maxEdge = tableRightEdges.OrderByDescending(x => x).Take(Math.Max(2, tableRightEdges.Count / 3)).Average();
            // Snap to nearest vertical divider if within 18pt
            var nearV = innerV
                .Where(v => Math.Abs(v.X - maxEdge) <= 18.0 && v.Top > minY && v.Bottom < maxY)
                .Select(v => v.X)
                .ToList();
            return nearV.Count > 0 ? nearV.Max() : maxEdge + 4.0;
        }

        var vCandidates = innerV
            .Where(v => v.X >= minX && v.X <= maxX && v.Top > minY && v.Bottom < maxY)
            .Select(v => new VSeg(v.X, Math.Max(v.Bottom, minY), Math.Min(v.Top, maxY)))
            .GroupBy(v => Math.Round(v.X / 3.0) * 3.0)
            .Select(g => (X: g.Average(v => v.X), Span: MergeSpanLength(g.Select(v => (v.Bottom, v.Top)))))
            .Where(c => c.Span >= bandH * 0.35)
            .OrderByDescending(c => c.X)
            .ToList();

        return vCandidates.Count > 0 ? vCandidates[0].X : null;
    }

    private static double? DetectUpperVerticalDivider(
        List<VSeg> innerV,
        double minY, double maxY,
        double searchMinX, double searchMaxX)
    {
        double bandH = maxY - minY;
        var clipped = innerV
            .Where(v => v.X >= searchMinX && v.X <= searchMaxX && v.Top > minY && v.Bottom < maxY)
            .Select(v => new VSeg(v.X, Math.Max(v.Bottom, minY), Math.Min(v.Top, maxY)))
            .Where(v => v.Top - v.Bottom >= 40.0)
            .GroupBy(v => Math.Round(v.X / 3.0) * 3.0)
            .Select(g => (X: g.Average(v => v.X), Span: MergeSpanLength(g.Select(v => (v.Bottom, v.Top)))))
            .Where(c => c.Span >= bandH * 0.45)
            .ToList();

        if (clipped.Count == 0) return null;

        double maxSpan = clipped.Max(c => c.Span);
        var strong = clipped.Where(c => c.Span >= maxSpan * 0.78).ToList();
        return strong.Min(c => c.X);
    }

    internal sealed record CadPanelRect(string Name, double Left, double Right, double Bottom, double Top, bool IsNotes);

    internal static List<CadPanelRect> DetectCadPanelRects(Page page, bool splitUpperLeftSubTables = false)
    {
        CollectVectorLineSegments(page, out var hSegs, out var vSegs);
        var (inL, inR, inB, inT) = DetectInnerSheetBounds(page, hSegs, vSegs);
        double frameW = Math.Max(1.0, inR - inL);
        double frameH = Math.Max(1.0, inT - inB);

        var innerH = hSegs.Where(h => h.Right > inL - 2 && h.Left < inR + 2 && h.Y > inB - 2 && h.Y < inT + 2).ToList();
        var innerV = vSegs.Where(v => v.Top > inB - 2 && v.Bottom < inT + 2 && v.X > inL - 2 && v.X < inR + 2).ToList();

        double bottomBandTopY = DetectBottomTableBandTopY(innerH, inL, inR, inB, inT, frameW, frameH);
        double? leftPanelMaxX = DetectLeftTableRightWall(innerH, innerV, bottomBandTopY, inT, inL, frameW);
        double? rightPanelMinX = DetectUpperVerticalDivider(innerV, bottomBandTopY, inT, inL + frameW * 0.62, inR - frameW * 0.12);
        var bottomDividers = DetectBottomVerticalDividers(innerH, innerV, inB, bottomBandTopY, inL, inR, frameW);

        var panels = new List<CadPanelRect>();
        if (leftPanelMaxX.HasValue && leftPanelMaxX.Value > inL + 60)
        {
            if (splitUpperLeftSubTables)
            {
                var ulH = innerH.Where(h => h.Left < leftPanelMaxX.Value + 4 && h.Right > inL - 4 && h.Y > bottomBandTopY + 2 && h.Y < inT - 2).ToList();
                var ulV = innerV.Where(v => v.X >= inL - 2 && v.X <= leftPanelMaxX.Value + 2 && v.Top > bottomBandTopY + 2).ToList();
                var subBounds = DetectStackedSubTableYBounds(ulH, ulV, inL, leftPanelMaxX.Value, bottomBandTopY, inT);
                if (subBounds.Count >= 2)
                {
                    foreach (var st in subBounds)
                    {
                        var stH = ulH.Where(h => h.Y >= st.YBot - 3.0 && h.Y <= st.YTop + 3.0 && h.Right - h.Left >= (leftPanelMaxX.Value - inL) * 0.20).ToList();
                        double sx0 = stH.Count > 0 ? Math.Max(inL, stH.Min(h => h.Left) - 2.0) : inL;
                        double sx1 = stH.Count > 0 ? Math.Min(leftPanelMaxX.Value, stH.Max(h => h.Right) + 2.0) : leftPanelMaxX.Value;
                        panels.Add(new CadPanelRect("UpperLeft", sx0, sx1, Math.Max(bottomBandTopY, st.YBot - 4.0), Math.Min(inT, st.YTop + 4.0), IsNotes: false));
                    }
                }
                else
                {
                    panels.Add(new CadPanelRect("UpperLeft", inL, leftPanelMaxX.Value, bottomBandTopY, inT, IsNotes: false));
                }
            }
            else
            {
                panels.Add(new CadPanelRect("UpperLeft", inL, leftPanelMaxX.Value, bottomBandTopY, inT, IsNotes: false));
            }
        }
        if (rightPanelMinX.HasValue && rightPanelMinX.Value < inR - 60)
        {
            panels.Add(new CadPanelRect("UpperRight", rightPanelMinX.Value, inR, bottomBandTopY, inT, IsNotes: true));
        }

        double cursorX = inL;
        int bIdx = 0;
        foreach (var divX in bottomDividers)
        {
            if (divX - cursorX >= 80.0)
            {
                bIdx++;
                panels.Add(new CadPanelRect($"BottomPanel{bIdx}", cursorX, divX, inB, bottomBandTopY, IsNotes: false));
                cursorX = divX;
            }
        }
        if (inR - cursorX >= 80.0)
        {
            bIdx++;
            panels.Add(new CadPanelRect($"BottomPanel{bIdx}", cursorX, inR, inB, bottomBandTopY, IsNotes: false));
        }

        return panels;
    }

    internal static void AssembleCadPanelsFromExternal(
        List<List<string>> upperLeftRows,
        List<MergedCellRange> upperLeftMerges,
        List<List<string>> upperRightRows,
        List<(List<List<string>> Rows, List<MergedCellRange> Merges)> bottomPanels,
        out List<List<string>> tableRows,
        out List<MergedCellRange> mergedRanges) =>
        AssembleCombinedCadSheet(upperLeftRows, upperLeftMerges, upperRightRows, bottomPanels, out tableRows, out mergedRanges);

    private static List<double> DetectBottomVerticalDividers(
        List<HSeg> innerH,
        List<VSeg> innerV,
        double inB, double topY,
        double inL, double inR,
        double frameW)
    {
        double bandH = topY - inB;
        var candidates = innerV
            .Where(v => v.X > inL + frameW * 0.22 && v.X < inR - frameW * 0.16 && v.Top > inB && v.Bottom < topY)
            .Select(v => new VSeg(v.X, Math.Max(v.Bottom, inB), Math.Min(v.Top, topY)))
            .GroupBy(v => Math.Round(v.X / 4.0) * 4.0)
            .Select(g =>
            {
                double x = g.Average(v => v.X);
                double span = MergeSpanLength(g.Select(v => (v.Bottom, v.Top)));
                int crossings = innerH.Count(h =>
                    h.Y > inB + 8.0 && h.Y < topY - 8.0 &&
                    h.Left <= x - 14.0 && h.Right >= x + 14.0);
                return (X: x, Span: span, Crossings: crossings);
            })
            .Where(c => c.Span >= bandH * 0.85)
            .OrderBy(c => c.X)
            .ToList();

        // Cluster nearby dividers within 0.16 * frameW and prefer true panel walls (fewest interior H crossings)
        // over interior table column borders (many H row lines crossing straight through).
        var selected = new List<(double X, double Span, int Crossings)>();
        foreach (var cand in candidates)
        {
            if (selected.Count == 0 || cand.X - selected[^1].X >= frameW * 0.16)
            {
                selected.Add(cand);
                continue;
            }

            var prev = selected[^1];
            bool candBetter = cand.Crossings < prev.Crossings ||
                              (cand.Crossings == prev.Crossings && cand.Span > prev.Span + 2.0);
            if (candBetter)
            {
                selected[^1] = cand;
            }
        }
        return selected.Select(s => s.X).ToList();
    }

    private static double MergeSpanLength(IEnumerable<(double A, double B)> intervals)
    {
        var sorted = intervals.Select(i => (A: Math.Min(i.A, i.B), B: Math.Max(i.A, i.B))).OrderBy(i => i.A).ToList();
        if (sorted.Count == 0) return 0;

        double total = 0;
        double curA = sorted[0].A;
        double curB = sorted[0].B;
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].A <= curB + 8.0)
            {
                curB = Math.Max(curB, sorted[i].B);
            }
            else
            {
                total += curB - curA;
                curA = sorted[i].A;
                curB = sorted[i].B;
            }
        }
        return total + (curB - curA);
    }

    private static double MaxContiguousSpanLength(IEnumerable<(double A, double B)> intervals, double maxGap)
    {
        var sorted = intervals.Select(i => (A: Math.Min(i.A, i.B), B: Math.Max(i.A, i.B))).OrderBy(i => i.A).ToList();
        if (sorted.Count == 0) return 0;

        double best = 0;
        double curA = sorted[0].A;
        double curB = sorted[0].B;
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].A <= curB + maxGap)
            {
                curB = Math.Max(curB, sorted[i].B);
            }
            else
            {
                best = Math.Max(best, curB - curA);
                curA = sorted[i].A;
                curB = sorted[i].B;
            }
        }
        return Math.Max(best, curB - curA);
    }

    private static List<(double YTop, double YBot)> DetectStackedSubTableYBounds(
        List<HSeg> panelH,
        List<VSeg> panelV,
        double xMin,
        double xMax,
        double yMin,
        double yMax)
    {
        double panelW = Math.Max(1.0, xMax - xMin);
        var rowClusters = panelH
            .GroupBy(h => Math.Round(h.Y / 2.2) * 2.2)
            .Where(g => MaxContiguousSpanLength(g.Select(h => (h.Left, h.Right)), maxGap: 12.0) >= panelW * 0.24)
            .Select(g => g.Average(h => h.Y))
            .OrderByDescending(y => y)
            .ToList();

        var mergedRows = ClusterValuesDescending(rowClusters, 2.2);
        if (mergedRows.Count < 2) return new();

        var bounds = new List<(double YTop, double YBot)>();
        var curLines = new List<double> { mergedRows[0] };
        double panelHSpan = Math.Max(1.0, yMax - yMin);

        for (int i = 1; i < mergedRows.Count; i++)
        {
            double prevY = mergedRows[i - 1];
            double curY = mergedRows[i];
            double gap = prevY - curY;

            bool hasOuterVertSpan = panelV.Any(v =>
                (v.Top - v.Bottom) < panelHSpan * 0.88 &&
                v.Bottom <= curY + 3.0 && v.Top >= prevY - 3.0 &&
                (Math.Abs(v.X - xMin) <= 85.0 || Math.Abs(v.X - xMax) <= 85.0));

            if (!hasOuterVertSpan && gap >= 22.0 && curLines.Count >= 2)
            {
                bounds.Add((curLines[0], curLines[^1]));
                curLines.Clear();
            }
            curLines.Add(curY);
        }
        if (curLines.Count >= 2)
        {
            bounds.Add((curLines[0], curLines[^1]));
        }
        return bounds;
    }

    private static List<PdfWordRect> OcrCropRegion(
        SKBitmap fullBitmap,
        Page page,
        PaddleOcrAll ocrEngine,
        double pdfLeft,
        double pdfRight,
        double pdfBottom,
        double pdfTop,
        List<float> confidences,
        double insetLeftPt = 2.0,
        double insetRightPt = 2.0,
        bool lightProseCrop = false)
    {
        double sx = fullBitmap.Width / page.Width;
        double sy = fullBitmap.Height / page.Height;

        int pxLeft = Math.Clamp((int)Math.Floor((pdfLeft - insetLeftPt) * sx), 0, fullBitmap.Width - 1);
        int pxRight = Math.Clamp((int)Math.Ceiling((pdfRight + insetRightPt) * sx), pxLeft + 1, fullBitmap.Width);
        int pxTop = Math.Clamp((int)Math.Floor((page.Height - pdfTop - 2.0) * sy), 0, fullBitmap.Height - 1);
        int pxBottom = Math.Clamp((int)Math.Ceiling((page.Height - pdfBottom + 2.0) * sy), pxTop + 1, fullBitmap.Height);

        int cropW = pxRight - pxLeft;
        int cropH = pxBottom - pxTop;
        if (cropW < 16 || cropH < 16) return new List<PdfWordRect>();

        using var cropped = new SKBitmap(cropW, cropH);
        using (var canvas = new SKCanvas(cropped))
        {
            canvas.DrawBitmap(fullBitmap, new SKRectI(pxLeft, pxTop, pxRight, pxBottom), new SKRect(0, 0, cropW, cropH));
        }

        // Upscale compact sub-tables & narrow strips strongly so dense alternating rows never drop.
        // Skip heavy upscaling on large prose notes panels for Speed Balanced CPU throughput.
        bool isThinStrip = !lightProseCrop && (cropH < 85 || cropW < 160);
        bool isCompactSubTable = !lightProseCrop && !isThinStrip && cropW < 1050 && cropH < 420;
        double upscale = lightProseCrop
            ? 1.0
            : (isThinStrip
                ? Math.Clamp(110.0 / Math.Max(1, Math.Min(cropW, cropH)), 1.6, 3.0)
                : (isCompactSubTable ? 2.0 : ((cropW < 1050 && cropH < 1750) ? 1.35 : 1.0)));
        int pad = isThinStrip ? 12 : 0;
        SKBitmap targetBmp = cropped;
        SKBitmap? upscaledBmp = null;
        if (upscale > 1.05 || pad > 0)
        {
            int uw = Math.Min(1600, (int)Math.Round(cropW * upscale)) + pad * 2;
            int uh = Math.Min(1600, (int)Math.Round(cropH * upscale)) + pad * 2;
            upscaledBmp = new SKBitmap(uw, uh);
            using (var resizeCanvas = new SKCanvas(upscaledBmp))
            {
                resizeCanvas.Clear(SKColors.White);
                resizeCanvas.DrawBitmap(cropped, new SKRect(pad, pad, uw - pad, uh - pad));
            }
            targetBmp = upscaledBmp;
        }

        try
        {
            // Direct zero-copy BGRA -> BGR Mat (skips redundant PNG encode/decode, skew check, and CLAHE on crisp CAD renders)
            using var bgra = Mat.FromPixelData(targetBmp.Height, targetBmp.Width, MatType.CV_8UC4, targetBmp.GetPixels());
            using var bgr = new Mat();
            var mat = bgr;
            var conv = targetBmp.ColorType == SKColorType.Rgba8888 ? ColorConversionCodes.RGBA2BGR : ColorConversionCodes.BGRA2BGR;
            Cv2.CvtColor(bgra, mat, conv);
            if (mat.Empty()) return new List<PdfWordRect>();

            var strikeRects = new List<Rect>();
            strikeRects.AddRange(OpenCvVerificationService.DetectHsvHorizontalStrikes(mat, isBlue: true));
            strikeRects.AddRange(OpenCvVerificationService.DetectHsvHorizontalStrikes(mat, isBlue: false));

            int? prevMaxSize = ocrEngine.Detector.MaxSize;
            int maxDetCap = lightProseCrop ? 1152 : 1850;
            ocrEngine.Detector.MaxSize = Math.Min(maxDetCap, Math.Max(960, Math.Max(mat.Width, mat.Height)));
            PaddleOcrResult ocrRes;
            try
            {
                ocrRes = ocrEngine.Run(mat);
            }
            finally
            {
                ocrEngine.Detector.MaxSize = prevMaxSize;
            }
            double innerTargetW = Math.Max(1.0, targetBmp.Width - pad * 2);
            double innerTargetH = Math.Max(1.0, targetBmp.Height - pad * 2);
            double scaleX = cropW / innerTargetW;
            double scaleY = cropH / innerTargetH;

            var words = new List<PdfWordRect>(ocrRes.Regions.Length);
            foreach (var r in ocrRes.Regions)
            {
                var clean = PdfPigStrikethroughService.NormalizeCellText(r.Text);
                if (string.IsNullOrWhiteSpace(clean)) continue;

                confidences.Add(r.Score);
                var box = r.Rect.BoundingRect();

                // Map crop pixels -> original PDF points (accounting for white pad when applied)
                double origPxLeft = pxLeft + (box.Left - pad) * scaleX;
                double origPxRight = pxLeft + (box.Right - pad) * scaleX;
                double origPxTop = pxTop + (box.Top - pad) * scaleY;
                double origPxBot = pxTop + (box.Bottom - pad) * scaleY;

                double wLeft = origPxLeft / sx;
                double wRight = origPxRight / sx;
                double wTop = page.Height - origPxTop / sy;
                double wBottom = page.Height - origPxBot / sy;

                // Only check HSV colored pen strikes inside CAD boxes (never black CAD lines)
                bool isStruck = false;
                if (clean.Replace(".", "").Trim().Length >= 3 && strikeRects.Count > 0)
                {
                    double midBot = box.Y + box.Height * 0.20;
                    double midTop = box.Y + box.Height * 0.80;
                    foreach (var sr in strikeRects)
                    {
                        double srMidY = (sr.Top + sr.Bottom) / 2.0;
                        if (srMidY < midBot || srMidY > midTop) continue;
                        double overlap = Math.Max(0.0, Math.Min(sr.Right, box.Right) - Math.Max(sr.Left, box.Left));
                        if (overlap >= box.Width * 0.55)
                        {
                            isStruck = true;
                            break;
                        }
                    }
                }

                words.Add(new PdfWordRect(wLeft, wRight, wBottom, wTop, isStruck ? $"~~{clean}~~" : clean, isStruck, r.Score));
            }
            return words;
        }
        finally
        {
            upscaledBmp?.Dispose();
        }
    }

    private static void ExtractStackedBorderedSubTables(
        string panelName,
        List<PdfWordRect> words,
        List<HSeg> panelH,
        List<VSeg> panelV,
        double xMin, double xMax,
        double yMin, double yMax,
        SKBitmap fullBitmap,
        Page page,
        PaddleOcrAll ocrEngine,
        ILogger logger,
        List<List<string>> outRows,
        List<MergedCellRange> outMerges,
        List<CadCellDebugInfo> cellTraces,
        List<CadHeaderPath> headerHierarchy,
        List<string> verificationWarnings,
        List<(PdfWordRect Word, int Row, int Col, bool Warn)> overlayWords,
        List<(double L, double R, double B, double T, int Row, int Col, int RowSpan, int ColSpan)> overlayCells,
        bool isBottomPanel = false)
    {
        if (words.Count == 0) return;
        double panelW = Math.Max(1.0, xMax - xMin);

        // Merge collinear horizontal segments (gap <= 12pt) at the same Y so segmented CAD row borders count cleanly
        // without bridging across unrelated left/right sub-boxes in wide panels like Title Blocks.
        var rowClusters = panelH
            .GroupBy(h => Math.Round(h.Y / 2.2) * 2.2)
            .Where(g => MaxContiguousSpanLength(g.Select(h => (h.Left, h.Right)), maxGap: 12.0) >= panelW * 0.24)
            .Select(g => g.Average(h => h.Y))
            .OrderByDescending(y => y)
            .ToList();

        var mergedRows = ClusterValuesDescending(rowClusters, 2.2);
        if (mergedRows.Count < 2)
        {
            ExtractProseOrFallbackRows(words, outRows);
            return;
        }

        // Partition into vertically separate sub-tables wherever consecutive row lines have no vertical divider between them AND gap >= 18pt with words inside
        var subTableYBounds = new List<(double YTop, double YBot, List<double> RowLines)>();
        var curLines = new List<double> { mergedRows[0] };

        for (int i = 1; i < mergedRows.Count; i++)
        {
            double prevY = mergedRows[i - 1];
            double curY = mergedRows[i];
            double gap = prevY - curY;

            // Check if a sub-table vertical wall (excluding full-panel outer sheet frame lines) spans across this gap
            double panelHSpan = Math.Max(1.0, yMax - yMin);
            bool hasOuterVertSpan = panelV.Any(v =>
                (v.Top - v.Bottom) < panelHSpan * 0.88 &&
                v.Bottom <= curY + 3.0 && v.Top >= prevY - 3.0 &&
                (Math.Abs(v.X - xMin) <= 85.0 || Math.Abs(v.X - xMax) <= 85.0));

            if (!hasOuterVertSpan && gap >= 22.0 && curLines.Count >= 2)
            {
                subTableYBounds.Add((curLines[0], curLines[^1], new List<double>(curLines)));
                curLines.Clear();
            }
            curLines.Add(curY);
        }
        if (curLines.Count >= 2)
        {
            subTableYBounds.Add((curLines[0], curLines[^1], curLines));
        }

        // Extract each sub-table using its own local vertical grid columns
        List<double>? lastSubTableColLines = null;
        foreach (var st in subTableYBounds)
        {
            var bandWords = words.Where(w =>
            {
                double cy = (w.Bottom + w.Top) / 2.0;
                return cy <= st.YTop + 4.0 && cy >= st.YBot - 4.0;
            }).ToList();

            double stHeight = Math.Max(1.0, st.YTop - st.YBot);
            if (!isBottomPanel && st != subTableYBounds[0] && stHeight <= 350.0)
            {
                var subHoriz = panelH
                    .Where(h => h.Y >= st.YBot - 3.0 && h.Y <= st.YTop + 3.0 && h.Right - h.Left >= panelW * 0.20)
                    .ToList();
                double subMinX = subHoriz.Count > 0 ? subHoriz.Min(h => h.Left) : xMin;
                double subMaxX = subHoriz.Count > 0 ? subHoriz.Max(h => h.Right) : xMax;
                var hiResConfs = new List<float>();
                var hiResSubWords = OcrCropRegion(
                    fullBitmap, page, ocrEngine,
                    subMinX, subMaxX, st.YBot, st.YTop,
                    hiResConfs, insetLeftPt: 1.5, insetRightPt: 1.5);
                if (hiResSubWords.Count > bandWords.Count)
                {
                    bandWords = hiResSubWords;
                }
            }
            // Ignore tiny micro-dividers (< 20% of sub-table height) so badges/logos inside Title Blocks don't explode columns
            var stV = panelV
                .Where(v => v.Top > st.YBot + 4.0 && v.Bottom < st.YTop - 4.0)
                .GroupBy(v => Math.Round(v.X / 4.0) * 4.0)
                .Select(g => (X: g.Average(v => v.X), Span: MergeSpanLength(g.Select(v => (Math.Max(v.Bottom, st.YBot), Math.Min(v.Top, st.YTop))))))
                .Where(g => g.Span >= Math.Min(45.0, stHeight * 0.28) || (stHeight <= 140 && g.Span >= 18.0))
                .Select(g => g.X)
                .OrderBy(x => x)
                .ToList();

            var rowBorderVList = panelV
                .Where(v => v.Top > st.YBot + 1.0 && v.Bottom < st.YTop - 1.0)
                .ToList();

            var colLines = ClusterValuesAscending(stV, 5.0);
            if (colLines.Count < 2)
            {
                if (isBottomPanel) ExtractProseOrFallbackRows(bandWords, outRows);
                continue;
            }

            // Ensure outer panel boundaries bound first & last col cleanly
            if (colLines[0] > xMin + 12.0) colLines.Insert(0, xMin);
            if (colLines[^1] < xMax - 12.0) colLines.Add(xMax);
            lastSubTableColLines = colLines;

            // Detect title line right above table border (e.g., "BILL OF MATERIAL" or "TIE IN DETAILS")
            var aboveBandWords = words.Where(w =>
                (w.Bottom + w.Top) / 2.0 > st.YTop + 2.0 &&
                (w.Bottom + w.Top) / 2.0 <= st.YTop + 26.0 &&
                !outRows.Any(r => r.Any(c => c.Contains(w.Text, StringComparison.OrdinalIgnoreCase))))
                .ToList();
            if (aboveBandWords.Count > 0 && st == subTableYBounds[0])
            {
                var titleText = JoinOrderedWords(aboveBandWords);
                bool isDiagramNoise = Regex.IsMatch(titleText, @"^(?:ELEVATION\s+VIEW|PLAN\s+VIEW|\d{3,6}|[A-Z]\.?)$", RegexOptions.IgnoreCase);
                if (!isDiagramNoise && !string.IsNullOrWhiteSpace(titleText) && titleText.Length >= 3)
                {
                    int startRow = outRows.Count;
                    var titleRow = new List<string> { titleText };
                    int targetSpan = Math.Max(1, Math.Min(colLines.Count - 1, 7));
                    while (titleRow.Count < targetSpan) titleRow.Add(string.Empty);
                    outRows.Add(titleRow);
                    if (targetSpan > 1)
                    {
                        outMerges.Add(new MergedCellRange(startRow, 0, 1, targetSpan, true));
                    }
                }
            }

            // Populate row bands inside this sub-table using exact vector cell geometry (Rowspan + Colspan)
            int subStartRow = outRows.Count;
            int rawCols = colLines.Count - 1;
            var subRows = new List<List<string>>();
            var subCellBoxes = new List<List<SubTableCellBox>>();
            bool multiLevelHeaderZone = st.RowLines.Count >= 5;

            for (int r = 0; r < st.RowLines.Count - 1; r++)
            {
                double yTop = st.RowLines[r];
                double yBot = st.RowLines[r + 1];
                if (yTop - yBot < 4.0) continue;

                var rWords = bandWords.Where(w =>
                {
                    double cy = (w.Bottom + w.Top) / 2.0;
                    return cy >= yBot - 1.0 && cy < yTop + 1.0;
                }).ToList();

                if (rWords.Count == 0) continue;

                // Active vertical borders intersecting this row band [yBot..yTop] determine unmerged spanning cells
                double rowH = Math.Max(1.0, yTop - yBot);
                var rowActiveVs = rowBorderVList
                    .Where(v => Math.Min(v.Top, yTop) - Math.Max(v.Bottom, yBot) >= rowH * 0.25)
                    .Select(v => v.X)
                    .OrderBy(x => x)
                    .ToList();

                var slices = TrySplitTallUnruledBand(rWords, yTop - yBot, colLines);
                foreach (var slice in slices)
                {
                    double sTop = slices.Count == 1 ? yTop : slice.Max(w => w.Top) + 1.0;
                    double sBot = slices.Count == 1 ? yBot : slice.Min(w => w.Bottom) - 1.0;
                    int localRowIdx = subRows.Count;

                    var rowCells = Enumerable.Range(0, rawCols)
                        .Select(c => new SubTableCellBox
                        {
                            Row = localRowIdx,
                            Col = c,
                            Left = colLines[c],
                            Right = colLines[c + 1],
                            Bottom = sBot,
                            Top = sTop
                        })
                        .ToList();

                    // Compute vector-border horizontal colspan bounds when rowActiveVs omits inner column borders
                    for (int c = 0; c < rawCols; c++)
                    {
                        if (rowCells[c].Absorbed) continue;
                        int span = 1;
                        while (c + span < rawCols &&
                               rowActiveVs.Count > 0 &&
                               !rowActiveVs.Any(vx => Math.Abs(vx - colLines[c + span]) <= 5.0))
                        {
                            double borderX = colLines[c + span];
                            // Guard against collapsing separate data columns (e.g. BOM bottom row "34 | 10 | LIFTING LUG")
                            bool separateTokensOnBothSides =
                                localRowIdx >= 2 &&
                                rawCols >= 4 &&
                                slice.Any(w => w.Right <= borderX + 1.5 && w.Left >= colLines[c] - 2.0) &&
                                slice.Any(w => w.Left >= borderX - 1.5 && w.Right <= colLines[c + span + 1] + 2.0) &&
                                !slice.Any(w => w.Left < borderX - 2.0 && w.Right > borderX + 2.0);
                            if (separateTokensOnBothSides) break;

                            rowCells[c + span].Absorbed = true;
                            rowCells[c].Right = colLines[c + span + 1];
                            span++;
                        }
                        rowCells[c].ColSpan = span;
                    }

                    // Map every OCR word onto its exact unabsorbed vector cell (center + bbox overlap fallback)
                    foreach (var w in slice)
                    {
                        int targetCol = ResolveBestVectorCellCol(rowCells, colLines, w);
                        var targetCell = rowCells[targetCol];
                        targetCell.Words.Add(w);
                        if (w.Confidence < targetCell.MinConfidence)
                        {
                            targetCell.MinConfidence = w.Confidence;
                        }
                    }

                    var cells = new List<string>(rawCols);
                    foreach (var cell in rowCells)
                    {
                        cell.Text = cell.Words.Count > 0 ? JoinCellWords(cell.Words) : string.Empty;
                        cells.Add(cell.Text);
                    }

                    if (cells.Any(c => !string.IsNullOrWhiteSpace(c)))
                    {
                        subRows.Add(cells);
                        subCellBoxes.Add(rowCells);
                    }
                }
            }

            // Merge vertical header rowspans when PdfPig paths show NO horizontal border separating header rows in a column
            if (multiLevelHeaderZone && subCellBoxes.Count >= 3)
            {
                DetectVerticalHeaderRowSpans(subCellBoxes, panelH, colLines, logger);
            }

            // Verification layer: check OCR confidence + vertical/neighbor consistency + re-OCR flagged cells via borderless crops
            VerifyAndRefineSuspiciousCells(
                panelName,
                subRows,
                subCellBoxes,
                fullBitmap,
                page,
                ocrEngine,
                logger,
                cellTraces,
                verificationWarnings,
                overlayWords,
                overlayCells);

            var activeCols = new List<int>();
            for (int c = 0; c < rawCols; c++)
            {
                if (subRows.Any(r => !string.IsNullOrWhiteSpace(r[c])))
                {
                    activeCols.Add(c);
                }
            }

            // Map raw col index -> compacted col index so MergedCellRange & HeaderHierarchy stay exact
            var colRemap = new Dictionary<int, int>();
            for (int i = 0; i < activeCols.Count; i++) colRemap[activeCols[i]] = i;

            // Compact sparse Title Block / wide panels (> 8 cols) by folding compatible sparse neighbors
            var compactRows = CompactSparseSubTableColumns(subRows, activeCols, colRemap);
            if (compactRows.Count > 0)
            {
                foreach (var r in compactRows)
                {
                    outRows.Add(r);
                }

                // Emit vector-truth horizontal/vertical merges and reconstruct multi-level header hierarchy
                EmitVectorCellMergesAndHierarchy(
                    panelName,
                    subStartRow,
                    compactRows,
                    subCellBoxes,
                    colRemap,
                    outMerges,
                    headerHierarchy,
                    logger);

                // Auto-detect additional horizontal Merge & Center ranges on group header rows inside this sub-table
                for (int ri = subStartRow; ri < outRows.Count; ri++)
                {
                    var row = outRows[ri];
                    if (IsGroupHeaderRow(row))
                    {
                        AddContiguousBlankMerges(row, ri, outMerges);
                    }
                }
            }
        }

        // Capture any footer/stamp text strictly below the lowest sub-table line inside a bottom panel
        if (isBottomPanel)
        {
            if (subTableYBounds.Count > 0)
            {
                double lowestY = subTableYBounds.Min(s => s.YBot);
                var belowWords = words.Where(w => (w.Bottom + w.Top) / 2.0 < lowestY - 2.0).ToList();
                if (belowWords.Count > 0)
                {
                    if (lastSubTableColLines != null && lastSubTableColLines.Count >= 5 && lastSubTableColLines.Count <= 9)
                    {
                        var immediateRows = belowWords.Where(w => lowestY - (w.Bottom + w.Top) / 2.0 <= 26.0).ToList();
                        var lowerStamp = belowWords.Where(w => lowestY - (w.Bottom + w.Top) / 2.0 > 26.0).ToList();
                        if (immediateRows.Count > 0)
                        {
                            int nCols = lastSubTableColLines.Count - 1;
                            foreach (var ln in GroupWordsIntoVisualLines(immediateRows))
                            {
                                var mapped = Enumerable.Range(0, nCols).Select(_ => new List<PdfWordRect>()).ToList();
                                foreach (var w in ln)
                                {
                                    int col = ResolveCol(lastSubTableColLines, (w.Left + w.Right) / 2.0);
                                    mapped[col].Add(w);
                                }
                                var rowCellsTxt = mapped.Select(JoinCellWords).ToList();
                                if (rowCellsTxt.Any(c => !string.IsNullOrWhiteSpace(c)))
                                {
                                    outRows.Add(rowCellsTxt);
                                }
                            }
                        }
                        if (lowerStamp.Count > 0)
                        {
                            ExtractProseOrFallbackRows(lowerStamp, outRows);
                        }
                    }
                    else
                    {
                        ExtractProseOrFallbackRows(belowWords, outRows);
                    }
                }
            }
            else
            {
                ExtractProseOrFallbackRows(words, outRows);
            }
        }
    }

    private static int ResolveBestVectorCellCol(
        List<SubTableCellBox> rowCells,
        List<double> colLines,
        PdfWordRect word)
    {
        double cx = (word.Left + word.Right) / 2.0;
        int rawCol = ResolveCol(colLines, cx);
        if (rawCol >= 0 && rawCol < rowCells.Count && !rowCells[rawCol].Absorbed)
        {
            return rawCol;
        }

        // Walk back to the owning anchor of an unmerged colspan cell
        int walk = rawCol;
        while (walk > 0 && rowCells[walk].Absorbed) walk--;
        if (!rowCells[walk].Absorbed) return walk;

        // Fallback: pick active cell with maximum horizontal bounding-box overlap
        int bestCol = 0;
        double bestOverlap = -1.0;
        for (int c = 0; c < rowCells.Count; c++)
        {
            if (rowCells[c].Absorbed) continue;
            double overlap = Math.Min(rowCells[c].Right, word.Right) - Math.Max(rowCells[c].Left, word.Left);
            if (overlap > bestOverlap)
            {
                bestOverlap = overlap;
                bestCol = c;
            }
        }
        return bestCol;
    }

    private static void DetectVerticalHeaderRowSpans(
        List<List<SubTableCellBox>> subCellBoxes,
        List<HSeg> panelH,
        List<double> colLines,
        ILogger logger)
    {
        int checkRows = Math.Min(4, subCellBoxes.Count);
        int cols = subCellBoxes[0].Count;

        for (int r = 0; r < checkRows - 1; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                var upper = subCellBoxes[r][c];
                var lower = subCellBoxes[r + 1][c];
                if (upper.Absorbed || lower.Absorbed || upper.ColSpan != lower.ColSpan) continue;
                if (string.IsNullOrWhiteSpace(upper.Text) || !string.IsNullOrWhiteSpace(lower.Text)) continue;

                double boundaryY = (upper.Bottom + lower.Top) / 2.0;
                double spanW = Math.Max(1.0, upper.Right - upper.Left);
                double coveredH = MergeSpanLength(panelH
                    .Where(h => Math.Abs(h.Y - boundaryY) <= 3.5 && h.Right > upper.Left && h.Left < upper.Right)
                    .Select(h => (Math.Max(h.Left, upper.Left), Math.Min(h.Right, upper.Right))));

                if (coveredH < spanW * 0.45)
                {
                    upper.RowSpan++;
                    lower.Absorbed = true;
                    logger.LogDebug(
                        "[CAD-HEADER] Vertical header rowspan detected at R{Row}C{Col} ('{Text}'): RowSpan={Span}, no horizontal divider near Y={Y:F1}",
                        r, c, upper.Text, upper.RowSpan, boundaryY);
                }
            }
        }
    }

    private static void VerifyAndRefineSuspiciousCells(
        string panelName,
        List<List<string>> subRows,
        List<List<SubTableCellBox>> subCellBoxes,
        SKBitmap fullBitmap,
        Page page,
        PaddleOcrAll ocrEngine,
        ILogger logger,
        List<CadCellDebugInfo> cellTraces,
        List<string> verificationWarnings,
        List<(PdfWordRect Word, int Row, int Col, bool Warn)> overlayWords,
        List<(double L, double R, double B, double T, int Row, int Col, int RowSpan, int ColSpan)> overlayCells)
    {
        if (subRows.Count == 0 || subCellBoxes.Count == 0) return;
        int cols = subRows[0].Count;

        // Compute dominant decimal value per column (e.g. FX column mode "0.90") to catch subtle OCR digit swaps like 0.50 vs 0.90
        var colDominantDecimals = new Dictionary<int, (string ModeValue, int ModeCount, int TotalDecimals)>();
        for (int c = 0; c < cols; c++)
        {
            var decCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            int totalDec = 0;
            for (int r = 1; r < subRows.Count; r++)
            {
                var clean = subRows[r][c].Replace("~~", "").Trim();
                if (Regex.IsMatch(clean, @"^\d+\.\d{2}$"))
                {
                    totalDec++;
                    decCounts[clean] = decCounts.TryGetValue(clean, out int cnt) ? cnt + 1 : 1;
                }
            }
            if (totalDec >= 3 && decCounts.Count > 0)
            {
                var top = decCounts.OrderByDescending(kv => kv.Value).First();
                colDominantDecimals[c] = (top.Key, top.Value, totalDec);
            }
        }

        int reOcrBudget = 4;
        for (int r = 0; r < subCellBoxes.Count; r++)
        {
            var rowCells = subCellBoxes[r];
            for (int c = 0; c < rowCells.Count; c++)
            {
                var cell = rowCells[c];
                if (cell.Absorbed) continue;

                overlayCells.Add((cell.Left, cell.Right, cell.Bottom, cell.Top, cell.Row, cell.Col, cell.RowSpan, cell.ColSpan));
                if (string.IsNullOrWhiteSpace(cell.Text)) continue;

                string clean = cell.Text.Replace("~~", "").Trim();
                var reasons = new List<string>();
                bool needsReOcr = false;

                if (cell.MinConfidence < 0.90f)
                {
                    reasons.Add($"low OCR confidence ({cell.MinConfidence:P0} < 90%)");
                    if (cell.MinConfidence < 0.72f) needsReOcr = true;
                }

                // Letter 'O' inside numeric/unit token (e.g., 1OO%, 0.00OM, X-VALUE(0))
                if (Regex.IsMatch(clean, @"(?:\dO|O\d|O%|\d+\.\d+O|^EVEL\b)", RegexOptions.IgnoreCase))
                {
                    reasons.Add("suspicious glyph confusion ('O'/missing edge char)");
                    needsReOcr = true;
                }

                // Vertical column & horizontal neighbor outlier check for decimals (e.g. FX='0.50' while col mode & FY='0.90')
                if (r >= 1 &&
                    colDominantDecimals.TryGetValue(c, out var colStats) &&
                    colStats.ModeCount >= Math.Max(3, (int)Math.Ceiling(colStats.TotalDecimals * 0.65)) &&
                    Regex.IsMatch(clean, @"^\d+\.\d{2}$") &&
                    !string.Equals(clean, colStats.ModeValue, StringComparison.Ordinal))
                {
                    bool rightNeighborMatchesMode = c + 1 < cols &&
                        string.Equals(subRows[r][c + 1].Replace("~~", "").Trim(), colStats.ModeValue, StringComparison.Ordinal);
                    if (rightNeighborMatchesMode || LooksDigitConfusable(clean, colStats.ModeValue) || cell.MinConfidence < 0.97f)
                    {
                        reasons.Add($"value '{clean}' diverges from column median '{colStats.ModeValue}'");
                        needsReOcr = true;
                    }
                }

                // Run targeted borderless high-resolution per-cell re-OCR when seriously suspicious (budgeted for speed)
                if (needsReOcr && reOcrBudget > 0 && cell.Right - cell.Left >= 8.0 && cell.Top - cell.Bottom >= 6.0)
                {
                    reOcrBudget--;
                    if (TryReOcrCellBox(fullBitmap, page, cell, ocrEngine, out string reText, out float reConf))
                    {
                        bool fixesAnomaly = !Regex.IsMatch(reText, @"(?:\dO|O\d|O%)", RegexOptions.IgnoreCase) &&
                                            Regex.IsMatch(clean, @"(?:\dO|O\d|O%)", RegexOptions.IgnoreCase);
                        bool resolvesOutlier = colDominantDecimals.TryGetValue(c, out var cs) && reText == cs.ModeValue && reConf >= 0.85f;
                        if (reConf > cell.MinConfidence + 0.02f || fixesAnomaly || resolvesOutlier)
                        {
                            logger.LogInformation(
                                "[CAD-REOCR] {Panel} R{Row}C{Col}: '{Old}' ({OldConf:P0}) -> '{New}' ({NewConf:P0}) | Reasons: {Reasons}",
                                panelName, r, c, cell.Text, cell.MinConfidence, reText, reConf, string.Join("; ", reasons));
                            cell.Text = PdfPigStrikethroughService.NormalizeCellText(reText);
                            subRows[r][c] = cell.Text;
                            cell.MinConfidence = Math.Max(cell.MinConfidence, reConf);
                            cell.WasReOcred = true;
                            if (resolvesOutlier || (cell.MinConfidence >= 0.90f && !fixesAnomaly))
                            {
                                reasons.Clear();
                            }
                        }
                    }
                }

                if (reasons.Count > 0)
                {
                    cell.HasWarning = true;
                    cell.WarningReason = string.Join("; ", reasons);
                    verificationWarnings.Add($"{panelName} R{r + 1}C{c + 1} ('{cell.Text}'): {cell.WarningReason}");
                }

                string ocrBoxStr = cell.Words.Count > 0
                    ? $"[{cell.Words.Min(w => w.Left):F1},{cell.Words.Min(w => w.Bottom):F1}..{cell.Words.Max(w => w.Right):F1},{cell.Words.Max(w => w.Top):F1}]"
                    : "[]";
                string cellBoxStr = $"[{cell.Left:F1},{cell.Bottom:F1}..{cell.Right:F1},{cell.Top:F1}]";

                logger.LogDebug(
                    "[CAD-OCR-TRACE] {Panel} R{Row}C{Col} (span {RSpan}x{CSpan}) Text='{Text}' Conf={Conf:P0} OcrBox={OcrBox} VectorCell={CellBox} ReOCR={ReOcr} Warn={Warn}",
                    panelName, cell.Row, cell.Col, cell.RowSpan, cell.ColSpan, cell.Text, cell.MinConfidence,
                    ocrBoxStr, cellBoxStr, cell.WasReOcred, cell.HasWarning);

                cellTraces.Add(new CadCellDebugInfo(
                    panelName, cell.Row, cell.Col, cell.RowSpan, cell.ColSpan,
                    cell.Text, cell.MinConfidence, ocrBoxStr, cellBoxStr,
                    cell.WasReOcred, cell.HasWarning, cell.WarningReason));

                foreach (var w in cell.Words)
                {
                    overlayWords.Add((w, cell.Row, cell.Col, cell.HasWarning));
                }
            }
        }
    }

    private static bool LooksDigitConfusable(string a, string b)
    {
        if (a.Length != b.Length) return false;
        int diffCount = 0;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] == b[i]) continue;
            diffCount++;
            char ca = a[i], cb = b[i];
            bool pair = (ca == '5' && cb == '9') || (ca == '9' && cb == '5') ||
                        (ca == '6' && cb == '8') || (ca == '8' && cb == '6') ||
                        (ca == '3' && cb == '8') || (ca == '8' && cb == '3') ||
                        (ca == '0' && cb == '8') || (ca == '8' && cb == '0');
            if (!pair) return false;
        }
        return diffCount == 1;
    }

    private static bool TryReOcrCellBox(
        SKBitmap fullBitmap,
        Page page,
        SubTableCellBox cell,
        PaddleOcrAll ocrEngine,
        out string text,
        out float conf)
    {
        text = string.Empty;
        conf = 0f;

        double sx = fullBitmap.Width / page.Width;
        double sy = fullBitmap.Height / page.Height;

        // Inset inside PdfPig vector border so dark cell border strokes do not confuse OCR characters
        double insetX = Math.Min(1.6, (cell.Right - cell.Left) * 0.08);
        double insetY = Math.Min(1.6, (cell.Top - cell.Bottom) * 0.10);

        int pxL = Math.Clamp((int)Math.Floor((cell.Left + insetX) * sx), 0, fullBitmap.Width - 2);
        int pxR = Math.Clamp((int)Math.Ceiling((cell.Right - insetX) * sx), pxL + 2, fullBitmap.Width);
        int pxT = Math.Clamp((int)Math.Floor((page.Height - (cell.Top - insetY)) * sy), 0, fullBitmap.Height - 2);
        int pxB = Math.Clamp((int)Math.Ceiling((page.Height - (cell.Bottom + insetY)) * sy), pxT + 2, fullBitmap.Height);

        int w = pxR - pxL;
        int h = pxB - pxT;
        if (w < 6 || h < 6) return false;

        const double scale = 2.6;
        const int pad = 14;
        int outW = Math.Clamp((int)Math.Round(w * scale) + pad * 2, 48, 1200);
        int outH = Math.Clamp((int)Math.Round(h * scale) + pad * 2, 40, 800);

        using var cellBmp = new SKBitmap(outW, outH);
        using (var canvas = new SKCanvas(cellBmp))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(
                fullBitmap,
                new SKRectI(pxL, pxT, pxR, pxB),
                new SKRect(pad, pad, outW - pad, outH - pad));
        }

        using var bgra = Mat.FromPixelData(cellBmp.Height, cellBmp.Width, MatType.CV_8UC4, cellBmp.GetPixels());
        using var bgr = new Mat();
        Cv2.CvtColor(bgra, bgr, cellBmp.ColorType == SKColorType.Rgba8888 ? ColorConversionCodes.RGBA2BGR : ColorConversionCodes.BGRA2BGR);

        var res = ocrEngine.Run(bgr);
        if (res.Regions.Length == 0) return false;

        var ordered = res.Regions.OrderBy(x => x.Rect.Center.Y).ThenBy(x => x.Rect.Center.X).ToList();
        text = PdfPigStrikethroughService.NormalizeCellText(string.Join(" ", ordered.Select(x => x.Text.Trim())));
        conf = ordered.Min(x => x.Score);
        return !string.IsNullOrWhiteSpace(text);
    }

    private static void EmitVectorCellMergesAndHierarchy(
        string panelName,
        int subStartRow,
        List<List<string>> compactRows,
        List<List<SubTableCellBox>> subCellBoxes,
        Dictionary<int, int> colRemap,
        List<MergedCellRange> outMerges,
        List<CadHeaderPath> headerHierarchy,
        ILogger logger)
    {
        int rowLimit = Math.Min(compactRows.Count, subCellBoxes.Count);
        for (int r = 0; r < rowLimit; r++)
        {
            foreach (var box in subCellBoxes[r])
            {
                if (box.Absorbed || (box.ColSpan <= 1 && box.RowSpan <= 1)) continue;
                if (!colRemap.TryGetValue(box.Col, out int mappedCol)) continue;

                int mappedEndCol = mappedCol;
                for (int rawC = box.Col; rawC < box.Col + box.ColSpan; rawC++)
                {
                    if (colRemap.TryGetValue(rawC, out int mc) && mc > mappedEndCol)
                    {
                        mappedEndCol = mc;
                    }
                }
                int finalColSpan = mappedEndCol - mappedCol + 1;
                if (finalColSpan > 1 || box.RowSpan > 1)
                {
                    outMerges.Add(new MergedCellRange(
                        subStartRow + r,
                        mappedCol,
                        Math.Max(1, box.RowSpan),
                        Math.Max(1, finalColSpan),
                        CenterAlign: true));
                }
            }
        }

        // Reconstruct nested header paths (e.g. ALLOWABLE LOADS > FORCES(KN) > FX)
        int headerScanRows = Math.Min(4, compactRows.Count);
        if (headerScanRows < 2) return;

        int cols = compactRows[0].Count;
        // Identify leaf header row as the bottom-most row in top 4 rows containing leaf tokens like FX/FY/FZ/MX/MY/MZ or TIE IN NO.
        int leafRowIdx = -1;
        for (int r = 1; r < headerScanRows; r++)
        {
            if (compactRows[r].Any(c => c.Contains("FX", StringComparison.OrdinalIgnoreCase) ||
                                        c.Contains("MX", StringComparison.OrdinalIgnoreCase) ||
                                        c.Contains("TIE IN NO", StringComparison.OrdinalIgnoreCase)))
            {
                leafRowIdx = r;
            }
        }
        if (leafRowIdx <= 0) return;

        for (int c = 0; c < cols; c++)
        {
            var segments = new List<string>();
            for (int r = 0; r <= leafRowIdx; r++)
            {
                string val = compactRows[r][c]?.Replace("~~", "").Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(val))
                {
                    // Check if a horizontal merged parent covers (r, c)
                    var coveringMerge = outMerges.FirstOrDefault(m =>
                        m.Row <= subStartRow + r && subStartRow + r < m.Row + m.RowSpan &&
                        m.Col <= c && c < m.Col + m.ColSpan);
                    if (coveringMerge != null)
                    {
                        int relR = coveringMerge.Row - subStartRow;
                        if (relR >= 0 && relR < compactRows.Count && coveringMerge.Col < compactRows[relR].Count)
                        {
                            val = compactRows[relR][coveringMerge.Col]?.Replace("~~", "").Trim() ?? string.Empty;
                        }
                    }
                }
                if (!string.IsNullOrWhiteSpace(val) &&
                    !val.Contains("DETAILS", StringComparison.OrdinalIgnoreCase) &&
                    !val.StartsWith("(NOTE", StringComparison.OrdinalIgnoreCase) &&
                    (segments.Count == 0 || !segments[^1].Equals(val, StringComparison.OrdinalIgnoreCase)))
                {
                    segments.Add(val);
                }
            }

            if (segments.Count >= 2)
            {
                var fullPath = string.Join(" > ", segments);
                headerHierarchy.Add(new CadHeaderPath(c, fullPath, segments[^1]));
                logger.LogDebug("[CAD-HIERARCHY] {Panel} Col={Col}: {Path}", panelName, c, fullPath);
            }
        }
    }

    private static string? RenderMappingDebugOverlay(
        SKBitmap fullBitmap,
        Page page,
        List<(double L, double R, double B, double T, int Row, int Col, int RowSpan, int ColSpan)> cells,
        List<(PdfWordRect Word, int Row, int Col, bool Warn)> words,
        string outputPath,
        ILogger logger)
    {
        try
        {
            using var bgra = Mat.FromPixelData(fullBitmap.Height, fullBitmap.Width, MatType.CV_8UC4, fullBitmap.GetPixels());
            using var fullBgr = new Mat();
            Cv2.CvtColor(bgra, fullBgr, fullBitmap.ColorType == SKColorType.Rgba8888 ? ColorConversionCodes.RGBA2BGR : ColorConversionCodes.BGRA2BGR);

            double sx = fullBitmap.Width / page.Width;
            double sy = fullBitmap.Height / page.Height;

            // Green: PdfPig vector cell borders
            foreach (var cell in cells)
            {
                int x1 = Math.Clamp((int)Math.Round(cell.L * sx), 0, fullBgr.Width - 1);
                int x2 = Math.Clamp((int)Math.Round(cell.R * sx), 0, fullBgr.Width - 1);
                int y1 = Math.Clamp((int)Math.Round((page.Height - cell.T) * sy), 0, fullBgr.Height - 1);
                int y2 = Math.Clamp((int)Math.Round((page.Height - cell.B) * sy), 0, fullBgr.Height - 1);
                if (x2 > x1 && y2 > y1)
                {
                    Cv2.Rectangle(fullBgr, new Rect(x1, y1, x2 - x1, y2 - y1), new Scalar(0, 180, 0), 2);
                }
            }

            // Blue (or Red if warning): OCR word boxes + assigned (row, col) + confidence
            foreach (var (w, row, col, warn) in words)
            {
                int x1 = Math.Clamp((int)Math.Round(w.Left * sx), 0, fullBgr.Width - 1);
                int x2 = Math.Clamp((int)Math.Round(w.Right * sx), 0, fullBgr.Width - 1);
                int y1 = Math.Clamp((int)Math.Round((page.Height - w.Top) * sy), 0, fullBgr.Height - 1);
                int y2 = Math.Clamp((int)Math.Round((page.Height - w.Bottom) * sy), 0, fullBgr.Height - 1);
                if (x2 > x1 && y2 > y1)
                {
                    var color = warn ? new Scalar(0, 0, 255) : new Scalar(255, 120, 0);
                    Cv2.Rectangle(fullBgr, new Rect(x1, y1, x2 - x1, y2 - y1), color, warn ? 3 : 2);
                    if (row >= 0 && col >= 0)
                    {
                        var label = $"R{row}C{col} {(int)Math.Round(w.Confidence * 100)}%";
                        Cv2.PutText(fullBgr, label, new Point(x1, Math.Max(14, y1 - 3)),
                            HersheyFonts.HersheySimplex, 0.42, warn ? new Scalar(0, 0, 220) : new Scalar(200, 0, 200), 1);
                    }
                }
            }

            // Resize overlay to crisp readable <= 2800px width so disk output stays fast and lightweight
            Mat toSave = fullBgr;
            Mat? resized = null;
            if (fullBgr.Width > 2800)
            {
                double scale = 2800.0 / fullBgr.Width;
                resized = new Mat();
                Cv2.Resize(fullBgr, resized, new Size(2800, Math.Max(1, (int)Math.Round(fullBgr.Height * scale))));
                toSave = resized;
            }

            try
            {
                var dir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                Cv2.ImWrite(outputPath, toSave);
                return Path.GetFileName(outputPath);
            }
            finally
            {
                resized?.Dispose();
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not save CAD mapping debug overlay to {Path}", outputPath);
            return null;
        }
    }

    private static List<List<string>> CompactSparseSubTableColumns(
        List<List<string>> subRows,
        List<int> activeCols,
        Dictionary<int, int> colRemap)
    {
        if (activeCols.Count == 0 || subRows.Count == 0) return new List<List<string>>();

        var grid = subRows.Select(r => activeCols.Select(c => r[c]).ToList()).ToList();
        int cols = grid[0].Count;
        if (cols <= 10) return grid;

        // Greedily merge adjacent sparse columns when they share zero rows with simultaneous content
        while (cols > 8)
        {
            bool merged = false;
            for (int c = 0; c < cols - 1; c++)
            {
                int overlapCount = grid.Count(r => !string.IsNullOrWhiteSpace(r[c]) && !string.IsNullOrWhiteSpace(r[c + 1]));
                if (overlapCount == 0)
                {
                    for (int r = 0; r < grid.Count; r++)
                    {
                        if (string.IsNullOrWhiteSpace(grid[r][c]))
                        {
                            grid[r][c] = grid[r][c + 1];
                        }
                        grid[r].RemoveAt(c + 1);
                    }
                    foreach (var kv in colRemap.ToList())
                    {
                        if (kv.Value > c) colRemap[kv.Key] = kv.Value - 1;
                    }
                    cols--;
                    merged = true;
                    break;
                }
            }
            if (!merged) break;
        }
        return grid;
    }

    private static List<List<PdfWordRect>> TrySplitTallUnruledBand(
        List<PdfWordRect> rowWords,
        double bandH,
        List<double> colLines)
    {
        if (bandH < 40.0 || rowWords.Count < 8)
        {
            return new List<List<PdfWordRect>> { rowWords };
        }

        // Look at column 0 words stacked cleanly with distinct horizontal baselines (e.g. BOM Item 1..17)
        var col0Words = rowWords
            .Where(w => (w.Left + w.Right) / 2.0 >= colLines[0] - 2.0 &&
                        (w.Left + w.Right) / 2.0 < (colLines.Count > 1 ? colLines[1] : colLines[0] + 80))
            .Where(w => Regex.IsMatch(w.Text.Replace("~~", "").Trim(), @"^\d{1,3}$"))
            .OrderByDescending(w => (w.Bottom + w.Top) / 2.0)
            .ToList();

        if (col0Words.Count < 3)
        {
            return new List<List<PdfWordRect>> { rowWords };
        }

        var anchorsY = new List<double>();
        foreach (var aw in col0Words)
        {
            double cy = (aw.Bottom + aw.Top) / 2.0;
            if (anchorsY.Count == 0 || Math.Abs(anchorsY[^1] - cy) >= 6.0)
            {
                anchorsY.Add(cy);
            }
        }

        if (anchorsY.Count < 3)
        {
            return new List<List<PdfWordRect>> { rowWords };
        }

        var buckets = Enumerable.Range(0, anchorsY.Count).Select(_ => new List<PdfWordRect>()).ToList();
        foreach (var w in rowWords)
        {
            double wy = (w.Bottom + w.Top) / 2.0;
            int bestIdx = 0;
            double bestDist = double.MaxValue;
            for (int k = 0; k < anchorsY.Count; k++)
            {
                double d = Math.Abs(anchorsY[k] - wy);
                if (d < bestDist)
                {
                    bestDist = d;
                    bestIdx = k;
                }
            }
            buckets[bestIdx].Add(w);
        }

        return buckets.Where(b => b.Count > 0).ToList();
    }

    private static void ExtractNotesPanel(
        List<PdfWordRect> words,
        double panelLeft,
        double panelRight,
        List<List<string>> outRows)
    {
        if (words.Count == 0) return;
        double panelW = panelRight - panelLeft;

        // Group words top-to-bottom into horizontal lines
        var lines = GroupWordsIntoVisualLines(words);
        var currentNote = new StringBuilder();

        void FlushNote()
        {
            if (currentNote.Length == 0) return;
            var txt = PdfPigStrikethroughService.NormalizeCellText(currentNote.ToString().Trim());
            if (!string.IsNullOrWhiteSpace(txt))
            {
                outRows.Add(new List<string> { txt });
            }
            currentNote.Clear();
        }

        foreach (var line in lines)
        {
            var ordered = line
                .Where(w => w.Right >= panelLeft + 8.0)
                .Where(w => !(w.Left <= panelLeft + 5.0 && Regex.IsMatch(w.Text, @"^\d{2}\.\d{3}M$", RegexOptions.IgnoreCase)))
                .OrderBy(w => w.Left)
                .ToList();
            if (ordered.Count == 0) continue;

            // Check if a horizontal row has two widely separated columns (e.g. "MAINTENANCE SPACE" | "DRAIN NOZZLE")
            int maxGapIdx = -1;
            double maxGap = 0;
            for (int i = 1; i < ordered.Count; i++)
            {
                double gap = ordered[i].Left - ordered[i - 1].Right;
                if (gap > maxGap)
                {
                    maxGap = gap;
                    maxGapIdx = i;
                }
            }

            if (maxGap >= panelW * 0.16 && maxGapIdx > 0)
            {
                FlushNote();
                var leftPart = JoinOrderedWords(ordered.Take(maxGapIdx).ToList());
                var rightPart = JoinOrderedWords(ordered.Skip(maxGapIdx).ToList());
                var pairRow = new List<string> { leftPart };
                if (!string.IsNullOrWhiteSpace(rightPart)) pairRow.Add(rightPart);
                outRows.Add(pairRow);
                continue;
            }

            var lineText = JoinOrderedWords(ordered);
            if (string.IsNullOrWhiteSpace(lineText)) continue;

            if (NumberedNoteStartRegex.IsMatch(lineText) ||
                lineText.StartsWith("GENERAL NOTES", StringComparison.OrdinalIgnoreCase))
            {
                FlushNote();
                currentNote.Append(lineText);
            }
            else if (currentNote.Length > 0)
            {
                currentNote.Append(' ').Append(lineText);
            }
            else
            {
                currentNote.Append(lineText);
            }
        }
        FlushNote();
    }

    private static void ExtractProseOrFallbackRows(List<PdfWordRect> words, List<List<string>> outRows)
    {
        foreach (var line in GroupWordsIntoVisualLines(words))
        {
            var ordered = line.OrderBy(w => w.Left).ToList();
            if (ordered.Count == 0) continue;

            // Split on clear column gaps (>= 22pt) so adjacent Title block fields stay distinct
            var row = new List<string>();
            var chunk = new List<PdfWordRect> { ordered[0] };
            for (int i = 1; i < ordered.Count; i++)
            {
                if (ordered[i].Left - ordered[i - 1].Right >= 18.0)
                {
                    row.Add(JoinOrderedWords(chunk));
                    chunk.Clear();
                }
                chunk.Add(ordered[i]);
            }
            if (chunk.Count > 0) row.Add(JoinOrderedWords(chunk));

            if (row.Any(c => !string.IsNullOrWhiteSpace(c)))
            {
                outRows.Add(row);
            }
        }
    }

    private static void AssembleCombinedCadSheet(
        List<List<string>> upperLeftRows,
        List<MergedCellRange> upperLeftMerges,
        List<List<string>> upperRightRows,
        List<(List<List<string>> Rows, List<MergedCellRange> Merges)> bottomPanels,
        out List<List<string>> tableRows,
        out List<MergedCellRange> mergedRanges)
    {
        tableRows = new List<List<string>>();
        mergedRanges = new List<MergedCellRange>();

        int ulCols = upperLeftRows.Count > 0 ? upperLeftRows.Max(r => r.Count) : 0;
        int urCols = upperRightRows.Count > 0 ? upperRightRows.Max(r => r.Count) : 0;

        // Place bottom panels left-to-right (typically BOM Left [7 cols] + BOM Right [7 cols] + Title/Revision [6 cols])
        var panelStartCols = new List<int>();
        int bottomTotalCols = 0;
        foreach (var (pRows, _) in bottomPanels)
        {
            panelStartCols.Add(bottomTotalCols);
            bottomTotalCols += Math.Max(1, pRows.Max(r => r.Count));
        }

        // Right Notes align with the Title Block column on the right side (e.g. col 14) or immediately after Upper-Left
        int rightNotesStartCol = bottomPanels.Count >= 3
            ? panelStartCols[2]
            : Math.Max(ulCols + 1, Math.Max(10, bottomTotalCols - urCols));
        int totalCols = Math.Max(Math.Max(ulCols, rightNotesStartCol + urCols), bottomTotalCols);
        if (totalCols == 0) return;

        // Emit upper section: Upper-Left side-by-side with General Notes
        int upperCount = Math.Max(upperLeftRows.Count, upperRightRows.Count);
        for (int r = 0; r < upperCount; r++)
        {
            var combined = Enumerable.Repeat(string.Empty, totalCols).ToList();
            if (r < upperLeftRows.Count)
            {
                var lr = upperLeftRows[r];
                for (int c = 0; c < lr.Count && c < totalCols; c++) combined[c] = lr[c];
            }
            if (r < upperRightRows.Count)
            {
                var rr = upperRightRows[r];
                for (int c = 0; c < rr.Count && rightNotesStartCol + c < totalCols; c++)
                {
                    combined[rightNotesStartCol + c] = rr[c];
                }
                if (rr.Count == 1 && !string.IsNullOrWhiteSpace(rr[0]) && totalCols - rightNotesStartCol > 1)
                {
                    mergedRanges.Add(new MergedCellRange(tableRows.Count, rightNotesStartCol, 1, totalCols - rightNotesStartCol, CenterAlign: r == 0));
                }
            }
            if (combined.Any(c => !string.IsNullOrWhiteSpace(c)))
            {
                foreach (var m in upperLeftMerges.Where(x => x.Row == r))
                {
                    mergedRanges.Add(m with { Row = tableRows.Count });
                }
                tableRows.Add(combined);
            }
        }

        // Emit bottom section panels side-by-side
        if (bottomPanels.Count > 0)
        {
            int bottomStartRowIdx = tableRows.Count;
            int maxBottomRows = bottomPanels.Max(p => p.Rows.Count);
            for (int r = 0; r < maxBottomRows; r++)
            {
                var combined = Enumerable.Repeat(string.Empty, totalCols).ToList();
                for (int pIdx = 0; pIdx < bottomPanels.Count; pIdx++)
                {
                    var (pRows, pMerges) = bottomPanels[pIdx];
                    int colOffset = panelStartCols[pIdx];
                    if (r < pRows.Count)
                    {
                        var pr = pRows[r];
                        for (int c = 0; c < pr.Count && colOffset + c < totalCols; c++)
                        {
                            combined[colOffset + c] = pr[c];
                        }
                        foreach (var m in pMerges.Where(x => x.Row == r))
                        {
                            mergedRanges.Add(m with { Row = bottomStartRowIdx + r, Col = colOffset + m.Col });
                        }
                    }
                }
                if (combined.Any(c => !string.IsNullOrWhiteSpace(c)))
                {
                    tableRows.Add(combined);
                }
            }
        }
    }

    private static List<List<PdfWordRect>> GroupWordsIntoVisualLines(List<PdfWordRect> words)
    {
        var lines = new List<List<PdfWordRect>>();
        foreach (var w in words.OrderByDescending(x => (x.Bottom + x.Top) / 2.0))
        {
            double wy = (w.Bottom + w.Top) / 2.0;
            double wh = Math.Max(4.0, w.Top - w.Bottom);
            var match = lines.LastOrDefault();
            if (match != null)
            {
                double ly = match.Average(x => (x.Bottom + x.Top) / 2.0);
                double lh = Math.Max(4.0, match.Average(x => x.Top - x.Bottom));
                if (Math.Abs(wy - ly) <= Math.Max(3.5, Math.Min(wh, lh) * 0.55))
                {
                    match.Add(w);
                    continue;
                }
            }
            lines.Add(new List<PdfWordRect> { w });
        }
        return lines;
    }

    private static string JoinCellWords(List<PdfWordRect> cellWords)
    {
        if (cellWords.Count == 0) return string.Empty;
        var lines = GroupWordsIntoVisualLines(cellWords);
        var lineTexts = lines
            .Select(l => JoinOrderedWords(l.OrderBy(w => w.Left).ToList()))
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();
        return PdfPigStrikethroughService.NormalizeCellText(string.Join(" ", lineTexts));
    }

    private static string JoinOrderedWords(List<PdfWordRect> ordered)
    {
        if (ordered.Count == 0) return string.Empty;
        return PdfPigStrikethroughService.NormalizeCellText(
            PdfPigStrikethroughService.MergeAdjacentStruckMarkdown(
                string.Join(" ", ordered.Select(w => w.Text))));
    }

    private static int ResolveCol(List<double> colLines, double cx)
    {
        int numCols = colLines.Count - 1;
        if (cx < colLines[0]) return 0;
        if (cx >= colLines[^1]) return numCols - 1;
        for (int c = 0; c < numCols; c++)
        {
            bool last = c == numCols - 1;
            if (cx >= colLines[c] && (last ? cx <= colLines[c + 1] : cx < colLines[c + 1]))
            {
                return c;
            }
        }
        return numCols - 1;
    }

    private static bool IsGroupHeaderRow(List<string> row)
    {
        var nonEmpty = row.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        if (nonEmpty.Count == 0 || nonEmpty.Count > 5) return false;
        return nonEmpty.Any(c =>
            c.Contains("DETAILS", StringComparison.OrdinalIgnoreCase) ||
            c.Contains("ALLOWABLE", StringComparison.OrdinalIgnoreCase) ||
            c.Contains("LOADS", StringComparison.OrdinalIgnoreCase) ||
            c.Contains("MOMENTS", StringComparison.OrdinalIgnoreCase) ||
            c.Contains("BILL OF MATERIAL", StringComparison.OrdinalIgnoreCase) ||
            c.Contains("GENERAL NOTES", StringComparison.OrdinalIgnoreCase));
    }

    private static void AddContiguousBlankMerges(List<string> row, int rowIdx, List<MergedCellRange> merges)
    {
        int c = 0;
        while (c < row.Count)
        {
            if (string.IsNullOrWhiteSpace(row[c]))
            {
                c++;
                continue;
            }

            int span = 1;
            while (c + span < row.Count && string.IsNullOrWhiteSpace(row[c + span]))
            {
                span++;
            }

            // Only merge across intentional spanned label gaps (>= 2 cols total)
            if (span >= 2)
            {
                merges.Add(new MergedCellRange(rowIdx, c, 1, span, CenterAlign: true));
            }
            c += span;
        }
    }

    private static List<double> ClusterValuesDescending(List<double> values, double tol)
    {
        if (values.Count == 0) return new List<double>();
        var sorted = values.OrderByDescending(v => v).ToList();
        var res = new List<double>();
        double anchor = sorted[0], sum = sorted[0];
        int cnt = 1;
        for (int i = 1; i < sorted.Count; i++)
        {
            if (anchor - sorted[i] <= tol) { sum += sorted[i]; cnt++; }
            else { res.Add(sum / cnt); anchor = sorted[i]; sum = sorted[i]; cnt = 1; }
        }
        res.Add(sum / cnt);
        return res;
    }

    private static List<double> ClusterValuesAscending(List<double> values, double tol)
    {
        if (values.Count == 0) return new List<double>();
        var sorted = values.OrderBy(v => v).ToList();
        var res = new List<double>();
        double anchor = sorted[0], sum = sorted[0];
        int cnt = 1;
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i] - anchor <= tol) { sum += sorted[i]; cnt++; }
            else { res.Add(sum / cnt); anchor = sorted[i]; sum = sorted[i]; cnt = 1; }
        }
        res.Add(sum / cnt);
        return res;
    }
}

