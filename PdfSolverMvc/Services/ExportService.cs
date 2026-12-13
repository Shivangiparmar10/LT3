using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

// Exports extracted PDF pages to CSV or OpenXML Excel (.xlsx).
public class ExportService
{
    private sealed record EmbeddedExcelImage(
        string ImageId,
        string MediaEntryName,
        string MediaRelativeTarget,
        byte[] PngBytes,
        int RowIndex,
        int ColIndex,
        long CxEmu,
        long CyEmu,
        double RowHeightPt,
        double ColWidthChars);

    private static readonly Regex StruckSpanRegex = new(@"~~(.*?)~~", RegexOptions.Compiled);
    private readonly CsvExportService _csvExportService;

    public ExportService(CsvExportService? csvExportService = null)
    {
        _csvExportService = csvExportService ?? new CsvExportService();
    }

    public byte[] ExportToCsv(
        List<PdfPageContent> pages,
        bool excludeStruck = false,
        bool includePageHeaders = false)
    {
        return _csvExportService.ExportToCsv(pages, excludeStruck, includePageHeaders);
    }

    public byte[] ExportToExcel(
        PdfDocumentRecord document,
        List<PdfPageContent> pages,
        bool excludeStruck = false,
        string? imageFolder = null)
    {
        using var ms = new MemoryStream();
        CreateExcelFile(ms, document, pages, excludeStruck, imageFolder);
        return ms.ToArray();
    }

    public byte[] ExportToMarkdown(
        PdfDocumentRecord document,
        List<PdfPageContent> pages,
        bool excludeStruck = false)
    {
        var sb = new StringBuilder();
        var title = string.IsNullOrWhiteSpace(document?.OriginalFileName) ? "Extracted Document" : document.OriginalFileName;
        sb.AppendLine($"# {title}");
        sb.AppendLine();

        var cleanPages = pages ?? new List<PdfPageContent>();
        foreach (var page in cleanPages)
        {
            var rows = CsvExportService.BuildNormalizedCsvRows(page);
            if (rows.Count == 0) continue;

            sb.AppendLine($"## Page {page.PageNumber}");
            sb.AppendLine();

            int colCount = rows.Max(r => r?.Count ?? 0);
            if (colCount == 0) continue;

            string FormatMdCell(string? raw)
            {
                var text = PdfPigStrikethroughService.NormalizeCellText(raw ?? string.Empty);
                if (excludeStruck)
                {
                    text = StruckSpanRegex.Replace(text, string.Empty).Trim();
                }
                return text
                    .Replace("\r\n", "<br>")
                    .Replace("\n", "<br>")
                    .Replace("|", "\\|")
                    .Trim();
            }

            for (int r = 0; r < rows.Count; r++)
            {
                var row = rows[r] ?? new List<string>();
                var cells = Enumerable.Range(0, colCount)
                    .Select(c => c < row.Count ? FormatMdCell(row[c]) : string.Empty);
                sb.AppendLine($"| {string.Join(" | ", cells)} |");

                if (r == 0)
                {
                    var sep = Enumerable.Repeat("---", colCount);
                    sb.AppendLine($"| {string.Join(" | ", sep)} |");
                }
            }

            sb.AppendLine();
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public string RenderMarkdownDocument(
        PdfDocumentRecord document,
        List<PdfPageContent> pages,
        bool excludeStruck = false) =>
        Encoding.UTF8.GetString(ExportToMarkdown(document, pages, excludeStruck));

    /// <summary>
    /// Converts generated GFM Markdown (headings, pipe tables, &lt;br&gt; breaks, ~~strikethroughs~~)
    /// into sanitized Bootstrap-ready HTML for the Preview page.
    /// </summary>
    public static string RenderMarkdownToHtml(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return "<p class=\"text-muted mb-0\">No markdown content available.</p>";
        }

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var html = new StringBuilder();
        int i = 0;

        static string FormatInline(string rawCell)
        {
            var encoded = System.Net.WebUtility.HtmlEncode(rawCell);
            // Restore escaped pipes inside markdown cells cleanly and render <br> breaks
            encoded = encoded.Replace("\\|", "|").Replace("&lt;br&gt;", "<br/>");
            // Render ~~struck~~ cleanly as <del>
            encoded = Regex.Replace(encoded, @"~~(.*?)~~", "<del class=\"strike-text\">$1</del>");
            // Render **bold** and `code`
            encoded = Regex.Replace(encoded, @"\*\*(.+?)\*\*", "<strong>$1</strong>");
            encoded = Regex.Replace(encoded, @"`([^`]+)`", "<code>$1</code>");
            return encoded;
        }

        static List<string> SplitMdRow(string line)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('|')) trimmed = trimmed[1..];
            if (trimmed.EndsWith('|') && !trimmed.EndsWith("\\|")) trimmed = trimmed[..^1];

            var cells = new List<string>();
            var cur = new StringBuilder();
            for (int k = 0; k < trimmed.Length; k++)
            {
                if (trimmed[k] == '\\' && k + 1 < trimmed.Length && trimmed[k + 1] == '|')
                {
                    cur.Append("\\|");
                    k++;
                }
                else if (trimmed[k] == '|')
                {
                    cells.Add(cur.ToString().Trim());
                    cur.Clear();
                }
                else
                {
                    cur.Append(trimmed[k]);
                }
            }
            cells.Add(cur.ToString().Trim());
            return cells;
        }

        while (i < lines.Length)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                i++;
                continue;
            }

            if (line.StartsWith("# "))
            {
                html.AppendLine($"<h2 class=\"h4 fw-bold text-dark border-bottom pb-2 mb-3\">{FormatInline(line[2..].Trim())}</h2>");
                i++;
                continue;
            }
            if (line.StartsWith("## "))
            {
                html.AppendLine($"<h3 class=\"h5 fw-bold text-primary mt-4 mb-2\">{FormatInline(line[3..].Trim())}</h3>");
                i++;
                continue;
            }
            if (line.StartsWith("### "))
            {
                html.AppendLine($"<h4 class=\"h6 fw-semibold text-secondary mt-3 mb-2\">{FormatInline(line[4..].Trim())}</h4>");
                i++;
                continue;
            }

            // Markdown table block
            if (line.TrimStart().StartsWith('|') &&
                i + 1 < lines.Length &&
                Regex.IsMatch(lines[i + 1].Trim(), @"^\|[\s:\-\|]+\|$"))
            {
                var headerCells = SplitMdRow(line);
                var alignments = SplitMdRow(lines[i + 1])
                    .Select(s => s.StartsWith(':') && s.EndsWith(':') ? "text-center"
                        : s.EndsWith(':') ? "text-end" : "text-start")
                    .ToList();

                html.AppendLine("<div class=\"table-responsive mb-4 border rounded\">");
                html.AppendLine("<table class=\"table table-sm table-bordered table-hover align-middle mb-0 md-rendered-table\">");
                html.AppendLine("<thead class=\"table-light\"><tr>");
                for (int c = 0; c < headerCells.Count; c++)
                {
                    var alignCls = c < alignments.Count ? alignments[c] : "text-start";
                    html.Append($"<th class=\"{alignCls}\">{FormatInline(headerCells[c])}</th>");
                }
                html.AppendLine("</tr></thead><tbody>");

                i += 2;
                while (i < lines.Length && lines[i].TrimStart().StartsWith('|'))
                {
                    var rowCells = SplitMdRow(lines[i]);
                    html.Append("<tr>");
                    for (int c = 0; c < Math.Max(headerCells.Count, rowCells.Count); c++)
                    {
                        var val = c < rowCells.Count ? rowCells[c] : string.Empty;
                        var alignCls = c < alignments.Count ? alignments[c] : "text-start";
                        html.Append($"<td class=\"{alignCls}\">{FormatInline(val)}</td>");
                    }
                    html.AppendLine("</tr>");
                    i++;
                }

                html.AppendLine("</tbody></table></div>");
                continue;
            }

            html.AppendLine($"<p class=\"mb-2\">{FormatInline(line)}</p>");
            i++;
        }

        return html.ToString();
    }

    private void CreateExcelFile(
        MemoryStream ms,
        PdfDocumentRecord document,
        List<PdfPageContent> pages,
        bool excludeStruck,
        string? imageFolder)
    {
        var cleanPages = pages ?? new List<PdfPageContent>();
        if (cleanPages.Count == 0)
        {
            cleanPages = new List<PdfPageContent> { new() { PageNumber = 1, TableRows = new() } };
        }

        var perSheetImages = new List<List<EmbeddedExcelImage>>(cleanPages.Count);
        for (int i = 0; i < cleanPages.Count; i++)
        {
            perSheetImages.Add(ResolveSheetImages(cleanPages[i], i + 1, imageFolder));
        }

        var drawingSheetIndices = Enumerable.Range(0, cleanPages.Count)
            .Where(i => perSheetImages[i].Count > 0)
            .Select(i => i + 1)
            .ToList();

        using var zip = new ZipArchive(ms, ZipArchiveMode.Create, true);

        WriteZipEntry(zip, "[Content_Types].xml", GenerateContentTypesXml(cleanPages.Count, drawingSheetIndices));
        WriteZipEntry(zip, "_rels/.rels", GenerateRootRelsXml());
        WriteZipEntry(zip, "xl/workbook.xml", GenerateWorkbookXml(cleanPages));
        WriteZipEntry(zip, "xl/_rels/workbook.xml.rels", GenerateWorkbookRelsXml(cleanPages.Count));
        WriteZipEntry(zip, "xl/styles.xml", GenerateStylesXml());

        for (int i = 0; i < cleanPages.Count; i++)
        {
            int sheetNum = i + 1;
            var p = cleanPages[i];
            var imgs = perSheetImages[i];
            var sheetXml = GenerateWorksheetXml(p, excludeStruck, imgs);
            WriteZipEntry(zip, $"xl/worksheets/sheet{sheetNum}.xml", sheetXml);

            if (imgs.Count > 0)
            {
                WriteZipEntry(zip, $"xl/worksheets/_rels/sheet{sheetNum}.xml.rels", GenerateWorksheetDrawingRelsXml(sheetNum));
                WriteZipEntry(zip, $"xl/drawings/_rels/drawing{sheetNum}.xml.rels", GenerateDrawingImageRelsXml(imgs));
                WriteZipEntry(zip, $"xl/drawings/drawing{sheetNum}.xml", GenerateDrawingXml(imgs));
                foreach (var img in imgs)
                {
                    WriteBinaryZipEntry(zip, img.MediaEntryName, img.PngBytes);
                }
            }
        }
    }

    private static List<EmbeddedExcelImage> ResolveSheetImages(PdfPageContent page, int sheetNum, string? imageFolder)
    {
        var result = new List<EmbeddedExcelImage>();
        if (string.IsNullOrWhiteSpace(imageFolder) || !Directory.Exists(imageFolder) || page.Images == null)
        {
            return result;
        }

        var rows = page.TableRows ?? new List<List<string>>();
        if (rows.Count == 0) return result;

        int imgCounter = 0;
        foreach (var img in page.Images.Where(i => i.IsMeaningfulPhoto && !string.IsNullOrWhiteSpace(i.RelativeFileName)))
        {
            var fullPath = Path.Combine(imageFolder, img.RelativeFileName);
            if (!File.Exists(fullPath)) continue;

            int rowIdx = img.TargetRowIndex ?? -1;
            int colIdx = img.TargetColIndex ?? -1;
            if (rowIdx < 0 || colIdx < 0 || rowIdx >= rows.Count || colIdx >= rows[rowIdx].Count)
            {
                var marker = $"[IMG: {img.ImageId}]";
                for (int r = 0; r < rows.Count && rowIdx < 0; r++)
                {
                    for (int c = 0; c < rows[r].Count; c++)
                    {
                        if (!string.IsNullOrEmpty(rows[r][c]) && rows[r][c].Contains(marker, StringComparison.OrdinalIgnoreCase))
                        {
                            rowIdx = r;
                            colIdx = c;
                            break;
                        }
                    }
                }
            }

            if (rowIdx < 0 || colIdx < 0)
            {
                rowIdx = 0;
                colIdx = 0;
            }

            byte[] pngBytes = File.ReadAllBytes(fullPath);
            if (pngBytes.Length == 0) continue;

            imgCounter++;
            // Size PNG at true PDF physical points (1 pt = 12700 EMU) so Excel shows it matching the PDF layout cleanly.
            double dispWpt = img.BoundsWidth >= 18.0 ? img.BoundsWidth : Math.Max(40.0, img.WidthPx * 0.75);
            double dispHpt = img.BoundsHeight >= 18.0 ? img.BoundsHeight : Math.Max(20.0, img.HeightPx * 0.75);
            double fitScale = Math.Min(1.0, Math.Min(220.0 / Math.Max(1.0, dispWpt), 140.0 / Math.Max(1.0, dispHpt)));
            dispWpt *= fitScale;
            dispHpt *= fitScale;

            long cxEmu = Math.Max(95250L, (long)Math.Round(dispWpt * 12700.0));
            long cyEmu = Math.Max(95250L, (long)Math.Round(dispHpt * 12700.0));
            double rowHt = Math.Min(140.0, Math.Max(34.0, dispHpt + 8.0));
            double colW = Math.Clamp(dispWpt / 5.2 + 2.0, 14.0, 48.0);

            var mediaFile = $"sheet{sheetNum}_img{imgCounter}.png";
            result.Add(new EmbeddedExcelImage(
                img.ImageId,
                $"xl/media/{mediaFile}",
                $"../media/{mediaFile}",
                pngBytes,
                rowIdx,
                colIdx,
                cxEmu,
                cyEmu,
                rowHt,
                colW));
        }

        return result;
    }

    private static string GenerateRootRelsXml() =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n" +
        "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">\n" +
        "  <Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>\n" +
        "</Relationships>";

    private static string GenerateWorkbookRelsXml(int sheetCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
        sb.AppendLine("  <Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
        for (int i = 0; i < sheetCount; i++)
        {
            sb.AppendLine($"  <Relationship Id=\"rId{i + 2}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{i + 1}.xml\"/>");
        }
        sb.AppendLine("</Relationships>");
        return sb.ToString();
    }

    private static string GenerateWorkbookXml(List<PdfPageContent> pages)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">");
        sb.AppendLine("  <sheets>");
        for (int i = 0; i < pages.Count; i++)
        {
            sb.AppendLine($"    <sheet name=\"Page {pages[i].PageNumber}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 2}\"/>");
        }
        sb.AppendLine("  </sheets>");
        sb.AppendLine("</workbook>");
        return sb.ToString();
    }

    private static string GenerateContentTypesXml(int sheetCount, List<int> drawingSheetIndices)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
        sb.AppendLine("  <Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
        sb.AppendLine("  <Default Extension=\"xml\" ContentType=\"application/xml\"/>");
        if (drawingSheetIndices.Count > 0)
        {
            sb.AppendLine("  <Default Extension=\"png\" ContentType=\"image/png\"/>");
        }
        sb.AppendLine("  <Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>");
        sb.AppendLine("  <Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");
        for (int i = 0; i < sheetCount; i++)
        {
            sb.AppendLine($"  <Override PartName=\"/xl/worksheets/sheet{i + 1}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
        }
        foreach (int sheetNum in drawingSheetIndices)
        {
            sb.AppendLine($"  <Override PartName=\"/xl/drawings/drawing{sheetNum}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.drawing+xml\"/>");
        }
        sb.AppendLine("</Types>");
        return sb.ToString();
    }

    private static string GenerateStylesXml()
    {
        return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n" +
               "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">\n" +
               "  <fonts count=\"3\">\n" +
               "    <font><name val=\"Calibri\"/><sz val=\"11\"/></font>\n" +
               "    <font><b/><name val=\"Calibri\"/><sz val=\"11\"/></font>\n" +
               "    <font><strike/><name val=\"Calibri\"/><sz val=\"11\"/><color rgb=\"FFC00000\"/></font>\n" +
               "  </fonts>\n" +
               "  <fills count=\"4\">\n" +
               "    <fill><patternFill patternType=\"none\"/></fill>\n" +
               "    <fill><patternFill patternType=\"gray125\"/></fill>\n" +
               "    <fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFF2F2F2\"/></patternFill></fill>\n" +
               "    <fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFE8F1FB\"/></patternFill></fill>\n" +
               "  </fills>\n" +
               "  <borders count=\"2\">\n" +
               "    <border><left/><right/><top/><bottom/></border>\n" +
               "    <border><left style=\"thin\"><color rgb=\"FFD0D0D0\"/></left><right style=\"thin\"><color rgb=\"FFD0D0D0\"/></right><top style=\"thin\"><color rgb=\"FFD0D0D0\"/></top><bottom style=\"thin\"><color rgb=\"FFD0D0D0\"/></bottom></border>\n" +
               "  </borders>\n" +
               "  <cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>\n" +
               "  <cellXfs count=\"5\">\n" +
               "    <xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\" applyFont=\"1\" applyAlignment=\"1\"><alignment vertical=\"center\" wrapText=\"1\"/></xf>\n" +
               "    <xf numFmtId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\" applyFont=\"1\" applyFill=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\" vertical=\"center\" wrapText=\"1\"/></xf>\n" +
               "    <xf numFmtId=\"0\" fontId=\"2\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\" applyFont=\"1\" applyAlignment=\"1\"><alignment vertical=\"center\" wrapText=\"1\"/></xf>\n" +
               "    <xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\" applyFont=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\" vertical=\"center\" wrapText=\"1\"/></xf>\n" +
               "    <xf numFmtId=\"0\" fontId=\"1\" fillId=\"3\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\" applyFont=\"1\" applyFill=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\" vertical=\"center\" wrapText=\"1\"/></xf>\n" +
               "  </cellXfs>\n" +
               "</styleSheet>";
    }

    private static string GenerateWorksheetXml(PdfPageContent page, bool excludeStruck, List<EmbeddedExcelImage> sheetImages)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">");

        if (sheetImages.Count > 0)
        {
            var colWidths = sheetImages
                .GroupBy(i => i.ColIndex)
                .OrderBy(g => g.Key)
                .ToList();
            sb.AppendLine("  <cols>");
            foreach (var g in colWidths)
            {
                double w = g.Max(i => i.ColWidthChars);
                int colOneBased = g.Key + 1;
                sb.AppendLine($"    <col min=\"{colOneBased}\" max=\"{colOneBased}\" width=\"{w.ToString("F1", CultureInfo.InvariantCulture)}\" customWidth=\"1\"/>");
            }
            sb.AppendLine("  </cols>");
        }

        sb.AppendLine("  <sheetData>");

        var rowHeights = sheetImages
            .GroupBy(i => i.RowIndex)
            .ToDictionary(g => g.Key, g => g.Max(i => i.RowHeightPt));

        var rows = page.TableRows ?? new List<List<string>>();
        var centeredCols = page.CenteredColumns?.ToHashSet() ?? new HashSet<int>();
        var centeredRows = page.CenteredRows?.ToHashSet() ?? new HashSet<int>();
        var mergedAnchors = BuildNonOverlappingMergeMap(rows, page.MergedRanges, out var validMerges);

        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            if (rowHeights.TryGetValue(r, out double ht))
            {
                sb.AppendLine($"    <row r=\"{r + 1}\" ht=\"{ht.ToString("F1", CultureInfo.InvariantCulture)}\" customHeight=\"1\">");
            }
            else
            {
                sb.AppendLine($"    <row r=\"{r + 1}\">");
            }

            for (int c = 0; c < row.Count; c++)
            {
                var text = row[c] ?? string.Empty;
                bool isStruck = text.Contains("~~");
                if (excludeStruck && isStruck)
                {
                    text = StruckSpanRegex.Replace(text, string.Empty).Trim();
                    isStruck = false;
                }

                bool isMergedCentered = mergedAnchors.TryGetValue((r, c), out bool mergeCenter) && mergeCenter;
                bool isCentered = isMergedCentered || centeredRows.Contains(r) || centeredCols.Contains(c);
                int styleId = isStruck
                    ? 2
                    : (r == 0 ? 1 : (isMergedCentered ? 4 : (isCentered ? 3 : 0)));

                string colLetter = GetExcelColumnName(c + 1);
                string cellRef = $"{colLetter}{r + 1}";

                // Clean out markdown ~~ for xlsx cell text
                var cleanText = text.Replace("~~", "").Trim();
                sb.AppendLine($"      <c r=\"{cellRef}\" t=\"inlineStr\" s=\"{styleId}\">");
                sb.AppendLine($"        <is><t>{EscapeXml(cleanText)}</t></is>");
                sb.AppendLine("      </c>");
            }
            sb.AppendLine("    </row>");
        }

        sb.AppendLine("  </sheetData>");
        if (validMerges.Count > 0)
        {
            sb.AppendLine($"  <mergeCells count=\"{validMerges.Count}\">");
            foreach (var m in validMerges)
            {
                string startRef = $"{GetExcelColumnName(m.Col + 1)}{m.Row + 1}";
                string endRef = $"{GetExcelColumnName(m.Col + m.ColSpan)}{m.Row + m.RowSpan}";
                sb.AppendLine($"    <mergeCell ref=\"{startRef}:{endRef}\"/>");
            }
            sb.AppendLine("  </mergeCells>");
        }
        if (sheetImages.Count > 0)
        {
            sb.AppendLine("  <drawing r:id=\"rId1\"/>");
        }
        sb.AppendLine("</worksheet>");
        return sb.ToString();
    }

    private static Dictionary<(int Row, int Col), bool> BuildNonOverlappingMergeMap(
        List<List<string>> rows,
        List<MergedCellRange>? rawMerges,
        out List<MergedCellRange> validMerges)
    {
        validMerges = new List<MergedCellRange>();
        var anchorMap = new Dictionary<(int Row, int Col), bool>();
        if (rawMerges == null || rawMerges.Count == 0 || rows.Count == 0) return anchorMap;

        var occupied = new HashSet<(int R, int C)>();
        foreach (var m in rawMerges.OrderBy(x => x.Row).ThenBy(x => x.Col))
        {
            if (m.Row < 0 || m.Row >= rows.Count || m.Col < 0) continue;
            int rowCols = rows[m.Row]?.Count ?? 0;
            int maxR = Math.Min(rows.Count - 1, m.Row + Math.Max(1, m.RowSpan) - 1);
            int maxC = Math.Min(rowCols - 1, m.Col + Math.Max(1, m.ColSpan) - 1);
            int rSpan = maxR - m.Row + 1;
            int cSpan = maxC - m.Col + 1;
            if (rSpan <= 1 && cSpan <= 1) continue;

            bool overlaps = false;
            for (int rr = m.Row; rr <= maxR && !overlaps; rr++)
            {
                for (int cc = m.Col; cc <= maxC; cc++)
                {
                    if (occupied.Contains((rr, cc))) { overlaps = true; break; }
                }
            }
            if (overlaps) continue;

            for (int rr = m.Row; rr <= maxR; rr++)
            {
                for (int cc = m.Col; cc <= maxC; cc++)
                {
                    occupied.Add((rr, cc));
                }
            }

            var norm = new MergedCellRange(m.Row, m.Col, rSpan, cSpan, m.CenterAlign);
            validMerges.Add(norm);
            anchorMap[(m.Row, m.Col)] = m.CenterAlign;
        }
        return anchorMap;
    }

    private static string GenerateWorksheetDrawingRelsXml(int sheetNum) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n" +
        "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">\n" +
        $"  <Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/drawing\" Target=\"../drawings/drawing{sheetNum}.xml\"/>\n" +
        "</Relationships>";

    private static string GenerateDrawingImageRelsXml(List<EmbeddedExcelImage> imgs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
        for (int k = 0; k < imgs.Count; k++)
        {
            sb.AppendLine($"  <Relationship Id=\"rId{k + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/image\" Target=\"{EscapeXml(imgs[k].MediaRelativeTarget)}\"/>");
        }
        sb.AppendLine("</Relationships>");
        return sb.ToString();
    }

    private static string GenerateDrawingXml(List<EmbeddedExcelImage> imgs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.AppendLine("<xdr:wsDr xmlns:xdr=\"http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">");
        for (int k = 0; k < imgs.Count; k++)
        {
            var im = imgs[k];
            sb.AppendLine("  <xdr:oneCellAnchor>");
            sb.AppendLine("    <xdr:from>");
            sb.AppendLine($"      <xdr:col>{im.ColIndex}</xdr:col>");
            sb.AppendLine("      <xdr:colOff>19050</xdr:colOff>");
            sb.AppendLine($"      <xdr:row>{im.RowIndex}</xdr:row>");
            sb.AppendLine("      <xdr:rowOff>19050</xdr:rowOff>");
            sb.AppendLine("    </xdr:from>");
            sb.AppendLine($"    <xdr:ext cx=\"{im.CxEmu}\" cy=\"{im.CyEmu}\"/>");
            sb.AppendLine("    <xdr:pic>");
            sb.AppendLine("      <xdr:nvPicPr>");
            sb.AppendLine($"        <xdr:cNvPr id=\"{k + 2}\" name=\"{EscapeXml(im.ImageId)}\"/>");
            sb.AppendLine("        <xdr:cNvPicPr><a:picLocks noChangeAspect=\"1\"/></xdr:cNvPicPr>");
            sb.AppendLine("      </xdr:nvPicPr>");
            sb.AppendLine("      <xdr:blipFill>");
            sb.AppendLine($"        <a:blip r:embed=\"rId{k + 1}\"/>");
            sb.AppendLine("        <a:stretch><a:fillRect/></a:stretch>");
            sb.AppendLine("      </xdr:blipFill>");
            sb.AppendLine("      <xdr:spPr>");
            sb.AppendLine($"        <a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"{im.CxEmu}\" cy=\"{im.CyEmu}\"/></a:xfrm>");
            sb.AppendLine("        <a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom>");
            sb.AppendLine("      </xdr:spPr>");
            sb.AppendLine("    </xdr:pic>");
            sb.AppendLine("    <xdr:clientData/>");
            sb.AppendLine("  </xdr:oneCellAnchor>");
        }
        sb.AppendLine("</xdr:wsDr>");
        return sb.ToString();
    }

    private static void WriteZipEntry(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, Encoding.UTF8);
        writer.Write(content);
    }

    private static void WriteBinaryZipEntry(ZipArchive zip, string entryName, byte[] data)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
        using var stream = entry.Open();
        stream.Write(data, 0, data.Length);
    }

    private static string GetExcelColumnName(int columnNumber)
    {
        string columnName = "";
        while (columnNumber > 0)
        {
            int modulo = (columnNumber - 1) % 26;
            columnName = Convert.ToChar('A' + modulo) + columnName;
            columnNumber = (columnNumber - modulo) / 26;
        }
        return columnName;
    }

    private static string EscapeXml(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&apos;");
    }
}
