using Microsoft.Extensions.Logging.Abstractions;
using PdfSolverMvc.Models;
using PdfSolverMvc.Services;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace PdfSolverMvc.Tests;

public class CorrectionMemoryAndLayoutTests : IDisposable
{
    private readonly string _tempDir;

    public CorrectionMemoryAndLayoutTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"PdfSolverLayoutTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void ApplyRules_MoveRowUpAndDown_ReordersMatchingRows()
    {
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "Code", "Item", "Rating" },
                    new() { "A", "Equal tee", "300" },
                    new() { "B", "Reducing tee", "300" },
                    new() { "C", "Branch fitting", "300" }
                }
            }
        };

        var moveUpRule = new CorrectionRule
        {
            RuleType = CorrectionRuleType.MoveRowUp,
            FindText = "Reducing tee",
            ReplaceWith = "1",
            Enabled = true
        };
        int hitsUp = CorrectionMemoryService.ApplyRules(pages, new[] { moveUpRule });
        Assert.Equal(1, hitsUp);
        Assert.Equal("B", pages[0].TableRows[1][0]);
        Assert.Equal("A", pages[0].TableRows[2][0]);

        var moveDownRule = new CorrectionRule
        {
            RuleType = CorrectionRuleType.MoveRowDown,
            FindText = "Equal tee",
            ReplaceWith = "1",
            Enabled = true
        };
        int hitsDown = CorrectionMemoryService.ApplyRules(pages, new[] { moveDownRule });
        Assert.Equal(1, hitsDown);
        Assert.Equal("C", pages[0].TableRows[2][0]);
        Assert.Equal("A", pages[0].TableRows[3][0]);
    }

    [Fact]
    public void ApplyRules_MoveColumnLeftAndRight_ReordersColumnsAcrossAllRows()
    {
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "Code", "Rating", "Item" },
                    new() { "A", "300", "Equal tee" },
                    new() { "B", "300", "Reducing tee" }
                }
            }
        };

        var moveColLeft = new CorrectionRule
        {
            RuleType = CorrectionRuleType.MoveColumnLeft,
            FindText = "Item",
            ReplaceWith = "1",
            Enabled = true
        };
        int hitsLeft = CorrectionMemoryService.ApplyRules(pages, new[] { moveColLeft });
        Assert.Equal(1, hitsLeft);
        Assert.Equal(new[] { "Code", "Item", "Rating" }, pages[0].TableRows[0]);
        Assert.Equal(new[] { "A", "Equal tee", "300" }, pages[0].TableRows[1]);

        var moveColRight = new CorrectionRule
        {
            RuleType = CorrectionRuleType.MoveColumnRight,
            FindText = "Code",
            ReplaceWith = "2",
            Enabled = true
        };
        int hitsRight = CorrectionMemoryService.ApplyRules(pages, new[] { moveColRight });
        Assert.Equal(1, hitsRight);
        Assert.Equal(new[] { "Item", "Rating", "Code" }, pages[0].TableRows[0]);
        Assert.Equal(new[] { "Equal tee", "300", "A" }, pages[0].TableRows[1]);
    }

    [Fact]
    public void ApplyRules_MoveCellUpDownLeftRight_MergesAndCleansEmptyRows()
    {
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "Notes", "Value", "Extra" },
                    new() { "Piping class design meets full", "", "HeaderTail" },
                    new() { "vacuum", "49.6", "" }
                }
            }
        };

        var rules = new[]
        {
            new CorrectionRule { RuleType = CorrectionRuleType.MoveCellUp, FindText = "vacuum", ReplaceWith = "1", Enabled = true },
            new CorrectionRule { RuleType = CorrectionRuleType.MoveCellLeft, FindText = "HeaderTail", ReplaceWith = "1", Enabled = true },
            new CorrectionRule { RuleType = CorrectionRuleType.MoveCellRight, ColumnFilter = "Value", FindText = "49.6", ReplaceWith = "1", Enabled = true },
            new CorrectionRule { RuleType = CorrectionRuleType.MoveCellDown, ColumnFilter = "Value", FindText = "HeaderTail", ReplaceWith = "1", Enabled = true }
        };

        int hits = CorrectionMemoryService.ApplyRules(pages, rules);
        Assert.Equal(4, hits);
        Assert.Equal("Piping class design meets full vacuum", pages[0].TableRows[1][0]);
        Assert.Equal("HeaderTail", pages[0].TableRows[2][1]);
        Assert.Equal("49.6", pages[0].TableRows[2][2]);
    }

    [Fact]
    public async Task ExtractAsync_PipingClassPage2Layout_SplitsZonesAndKeepsNotesAndBranchMatrixAligned()
    {
        var pdfPath = Path.Combine(_tempDir, "pms_page2.pdf");
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var page = builder.AddPage(842, 595);

        // Top running header & bottom footer
        page.AddText("DEP 31.38.01.14-Gen Class 33421N, rev. 0 Page 2 of 10", 6, new PdfPoint(638, 568), font);
        page.AddText("M5TY-5-14-4007-Rev 1", 6, new PdfPoint(52, 26), font);
        page.AddText("Metric units", 6, new PdfPoint(759, 26), font);

        // Left zone: Design limits
        page.AddText("Design limits", 7, new PdfPoint(70.7, 537), font);
        page.AddText("Temperature (C)", 7, new PdfPoint(70.7, 529), font);
        page.AddText("-45", 7, new PdfPoint(134.9, 521), font);
        page.AddText("-29", 7, new PdfPoint(145.8, 521), font);
        page.DrawLine(new PdfPoint(144.0, 523.5), new PdfPoint(155.0, 523.5), 0.5);
        page.AddText("0", 7, new PdfPoint(165.6, 521), font);
        page.AddText("50", 7, new PdfPoint(181.7, 521), font);
        page.AddText("75", 7, new PdfPoint(199.5, 521), font);
        page.AddText("100", 7, new PdfPoint(215.4, 521), font);
        page.AddText("125", 7, new PdfPoint(233.2, 521), font);
        page.AddText("150", 7, new PdfPoint(250.9, 521), font);
        page.AddText("200", 7, new PdfPoint(270.5, 521), font);
        page.AddText("Pressure (Barg)", 7, new PdfPoint(70.7, 513), font);
        page.AddText("DN 15- 600", 7, new PdfPoint(70.7, 505), font);
        page.AddText("49.6", 7, new PdfPoint(138.5, 505), font);
        page.AddText("49.6", 7, new PdfPoint(160.9, 505), font);
        page.AddText("48.1", 7, new PdfPoint(178.7, 505), font);
        page.AddText("45.1", 7, new PdfPoint(196.5, 505), font);
        page.AddText("42.2", 7, new PdfPoint(214.2, 505), font);
        page.AddText("40.3", 7, new PdfPoint(232.0, 505), font);
        page.AddText("38.5", 7, new PdfPoint(249.7, 505), font);
        page.AddText("35.7", 7, new PdfPoint(269.2, 505), font);

        // Left zone: Notes with non-ascender words like vacuum / process / oxygen
        page.AddText("Notes", 7, new PdfPoint(70.7, 490), font);
        page.AddText("- When chlorides are present in the process fluid in conjunction with free", 7, new PdfPoint(70.7, 434), font);
        page.AddText("oxygen, the max. temperature is limited to 50 deg C.", 7, new PdfPoint(70.7, 426), font);
        page.AddText("- Piping class design meets full vacuum at ambient temperature condition", 7, new PdfPoint(70.7, 419), font);
        page.DrawLine(new PdfPoint(74.6, 421.5), new PdfPoint(275.0, 421.5), 0.5);

        // Left zone: Table of schedules
        page.AddText("Table of schedules", 7, new PdfPoint(88.5, 238), font);
        page.AddText("DN", 7, new PdfPoint(91.8, 230), font);
        page.AddText("Schedule", 7, new PdfPoint(106.2, 230), font);
        page.AddText("15", 7, new PdfPoint(92.9, 222), font);
        page.AddText("40S", 7, new PdfPoint(111.9, 222), font);
        page.AddText("300", 7, new PdfPoint(179.9, 222), font);
        page.AddText("40S", 7, new PdfPoint(196.5, 222), font);
        page.AddText("20", 7, new PdfPoint(92.9, 214), font);
        page.AddText("40S", 7, new PdfPoint(111.9, 214), font);
        page.AddText("350", 7, new PdfPoint(179.9, 214), font);
        page.AddText("30", 7, new PdfPoint(199.5, 214), font);
        page.AddText("25", 7, new PdfPoint(92.9, 206), font);
        page.AddText("10S", 7, new PdfPoint(111.9, 206), font);

        // Right zone: Branch connections 90 degrees (16 DN columns)
        page.AddText("Branch connections 90 degrees", 7, new PdfPoint(415.1, 537), font);
        page.AddText("Branch Size", 7, new PdfPoint(432.9, 529), font);
        page.AddText("Run", 7, new PdfPoint(416.9, 521), font);
        int[] branchDns = [15, 20, 25, 40, 50, 80, 100, 150, 200, 250, 300, 350, 400, 450, 500, 600];
        for (int i = 0; i < branchDns.Length; i++)
        {
            double x = 437.3 + i * 20.0;
            page.AddText(branchDns[i].ToString(), 7, new PdfPoint(x, 521), font);
        }
        page.AddText("size", 7, new PdfPoint(416.9, 513), font);
        page.AddText("600", 7, new PdfPoint(417.8, 505), font);
        for (int i = 0; i < branchDns.Length; i++)
        {
            double x = 439.0 + i * 20.0;
            string code = i < 4 ? "C" : (i < 10 ? "E" : (i < 15 ? "B" : "A"));
            page.AddText(code, 7, new PdfPoint(x, 505), font);
        }

        File.WriteAllBytes(pdfPath, builder.Build());

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);
        var result = await service.ExtractAsync(pdfPath, ExtractionMode.NativeOnly);

        var rows = result.Pages[0].TableRows;
        int leftIdx = rows.FindIndex(r => r.Any(c => c.Contains("[Left Zone]")));
        int rightIdx = rows.FindIndex(r => r.Any(c => c.Contains("[Right Zone]")));
        Assert.True(leftIdx >= 0 && rightIdx > leftIdx);

        // DN 15- 600 must NOT merge with 49.6
        var pressureRow = rows.Skip(leftIdx).Take(rightIdx - leftIdx)
            .FirstOrDefault(r => r.Any(c => c.Contains("DN 15- 600")));
        Assert.NotNull(pressureRow);
        Assert.DoesNotContain(pressureRow, c => c.Contains("DN 15- 600") && c.Contains("49.6"));
        Assert.Contains("49.6", pressureRow);

        // Notes must stay on one row without dropping "vacuum" or "process"
        var vacuumRow = rows.Skip(leftIdx).Take(rightIdx - leftIdx)
            .FirstOrDefault(r => r.Any(c => c.Contains("Piping class design meets full")));
        Assert.NotNull(vacuumRow);
        Assert.Contains("vacuum", vacuumRow[0]);

        // Table of schedules must keep DN and Schedule in separate columns
        var sched15Row = rows.Skip(leftIdx).Take(rightIdx - leftIdx)
            .FirstOrDefault(r => r.Any(c => c.Trim() == "15") && r.Any(c => c.Trim() == "40S"));
        Assert.NotNull(sched15Row);
        Assert.DoesNotContain(sched15Row, c => c.Contains("15 40S"));

        // Branch connections must keep Run separate from 15 and 600 separate from C
        var runHeaderRow = rows.Skip(rightIdx).FirstOrDefault(r => r.Any(c => c.Trim() == "Run"));
        Assert.NotNull(runHeaderRow);
        Assert.DoesNotContain(runHeaderRow, c => c.Contains("Run 15"));

        var row600 = rows.Skip(rightIdx).FirstOrDefault(r => r.Any(c => c.Trim() == "600"));
        Assert.NotNull(row600);
        Assert.DoesNotContain(row600, c => c.Contains("600 C"));
    }

    [Fact]
    public async Task ExtractAsync_RealSample14Pdf_IfPresent_ExtractsCleanly()
    {
        var pdfPath = @"C:\Users\Shivangi\LT2\LT2\PdfSolverMvc\UploadedPdfs\6f7489fe1cd8413ea9c0f25c54403c19_14_PDFsam_Extracted PMS 2_1.pdf";
        if (!File.Exists(pdfPath)) return;

        var service = new PdfExtractionService(NullLogger<PdfExtractionService>.Instance);

        var result = await service.ExtractAsync(pdfPath, ExtractionMode.TokenSaver);

        var rows = result.Pages[0].TableRows;
        int leftIdx = rows.FindIndex(r => r.Any(c => c.Contains("[Left Zone]")));
        int rightIdx = rows.FindIndex(r => r.Any(c => c.Contains("[Right Zone]")));
        Assert.True(leftIdx >= 0 && rightIdx > leftIdx);
        Assert.DoesNotContain(rows, r => r.Any(c => c.Contains("DN 15- 600") && c.Contains("49.6")));
        Assert.DoesNotContain(rows, r => r.Any(c => c.Contains("Run 15")));
        Assert.DoesNotContain(rows, r => r.Any(c => c.Contains("600 C")));
        Assert.DoesNotContain(rows, r => r.Any(c => c.Contains("15 40S")));
    }

    [Fact]
    public void ExportToMarkdown_FormatsPagesAsMarkdownTables()
    {
        var doc = new PdfDocumentRecord { OriginalFileName = "sample_pms.pdf" };
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "Code", "Item", "Rating" },
                    new() { "A", "Equal | tee", "300" },
                    new() { "B", "~~Old tee~~", "300" }
                }
            }
        };

        var mdBytes = new ExportService().ExportToMarkdown(doc, pages);
        var md = System.Text.Encoding.UTF8.GetString(mdBytes);

        Assert.Contains("# sample_pms.pdf", md);
        Assert.Contains("## Page 1", md);
        Assert.Contains("| Code | Item | Rating |", md);
        Assert.Contains("| --- | --- | --- |", md);
        Assert.Contains("| A | Equal \\| tee | 300 |", md);
        Assert.Contains("| B | ~~Old tee~~ | 300 |", md);
    }

    [Fact]
    public void ApplyRules_GaDrawingCorrections_FixesKnownOcrMisreads()
    {
        var pages = new List<PdfPageContent>
        {
            new()
            {
                PageNumber = 1,
                TableRows = new List<List<string>>
                {
                    new() { "GENERAL NOTES:-" },
                    new() { "2. MATERIAL SELECTION FOR PIPING SYSTEM SHALL FOLLOW THE REQUIREMENTS OF SAES-L-105 AND SAES-L-108." },
                    new() { "18. CBT TO DIRECTLY TERMINATE MOTOR POWER CABLE TO RESPECTIVE MOTOR TERMINAL BOX." },
                    new() { "27.BOPB ELEVATION TOLERANCE WILL BE (±) 36MM AS PER SITE CONDITION." },
                    new() { "ZAMIL PROCESS EQUIPMENT COMPANY LTD. DAMMAM-31492 CR: 2050014525 INDUSTRIAL LICENSE NO. 1175/S" },
                    new() { "POWER & LCS CABLE TRAY (305x102H)" }
                }
            }
        };

        var rules = new[]
        {
            new CorrectionRule { RuleType = CorrectionRuleType.ReplaceText, FindText = "REQUIREMENTS OF SAES-L-105 AND SAES-L-108.", ReplaceWith = "REQUIREMENTS OF SAES-L-132 AND SAES-L-105.", Enabled = true },
            new CorrectionRule { RuleType = CorrectionRuleType.ReplaceText, FindText = "18. CBT TO DIRECTLY TERMINATE", ReplaceWith = "18. L&T TO DIRECTLY TERMINATE", Enabled = true },
            new CorrectionRule { RuleType = CorrectionRuleType.ReplaceText, FindText = "27.BOPB ELEVATION TOLERANCE", ReplaceWith = "27.BOBP ELEVATION TOLERANCE", Enabled = true },
            new CorrectionRule { RuleType = CorrectionRuleType.ReplaceText, FindText = "DAMMAM-31492", ReplaceWith = "DAMMAM-31421", Enabled = true },
            new CorrectionRule { RuleType = CorrectionRuleType.ReplaceText, FindText = "CR: 2050014525", ReplaceWith = "CR: 2050004215/008", Enabled = true },
            new CorrectionRule { RuleType = CorrectionRuleType.ReplaceText, FindText = "INDUSTRIAL LICENSE NO. 1175/S", ReplaceWith = "INDUSTRIAL LICENCE NO. 1175/S", Enabled = true },
            new CorrectionRule { RuleType = CorrectionRuleType.ReplaceText, FindText = "(305x102H)", ReplaceWith = "(305Wx102H)", Enabled = true }
        };

        int hits = CorrectionMemoryService.ApplyRules(pages, rules);
        Assert.Equal(7, hits);
        Assert.Contains("SAES-L-132 AND SAES-L-105.", pages[0].TableRows[1][0]);
        Assert.StartsWith("18. L&T TO DIRECTLY TERMINATE", pages[0].TableRows[2][0]);
        Assert.StartsWith("27.BOBP ELEVATION TOLERANCE", pages[0].TableRows[3][0]);
        Assert.Contains("DAMMAM-31421", pages[0].TableRows[4][0]);
        Assert.Contains("CR: 2050004215/008", pages[0].TableRows[4][0]);
        Assert.Contains("INDUSTRIAL LICENCE NO. 1175/S", pages[0].TableRows[4][0]);
        Assert.Contains("(305Wx102H)", pages[0].TableRows[5][0]);
    }

    [Fact]
    public void GeminiService_DeserializeGeminiPayload_RepairsUnescapedQuotesAndTruncatedJson()
    {
        var malformed = """
            {"rows":[
              ["16. THESE "BONDING JUMPERS" SHALL BE INSTALLED", "1"X2"", "9' 10" ID"],
              ["Valves "marine", shall be selected", "Line 1
            Line 2", "OK"]
            ], "summary": "Extracted"}
            """;

        var parsed = GeminiService.DeserializeGeminiPayload(malformed);
        Assert.NotNull(parsed);
        Assert.NotNull(parsed!.Rows);
        Assert.Equal(2, parsed.Rows!.Count);
        Assert.Equal("16. THESE \"BONDING JUMPERS\" SHALL BE INSTALLED", parsed.Rows[0][0]);
        Assert.Equal("1\"X2\"", parsed.Rows[0][1]);
        Assert.Equal("9' 10\" ID", parsed.Rows[0][2]);
        Assert.Equal("Valves \"marine\", shall be selected", parsed.Rows[1][0]);
        Assert.Contains("Line 1\nLine 2", parsed.Rows[1][1]);

        var truncated = "{\"rows\":[[\"A\",\"B\"],[\"C\",\"D";
        var parsedTruncated = GeminiService.DeserializeGeminiPayload(truncated);
        Assert.NotNull(parsedTruncated);
        Assert.Equal(2, parsedTruncated!.Rows!.Count);
        Assert.Equal("D", parsedTruncated.Rows[1][1]);
    }
}
