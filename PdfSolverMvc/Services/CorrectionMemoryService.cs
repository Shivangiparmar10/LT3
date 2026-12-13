using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using PdfSolverMvc.Data;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

// Stores and applies deterministic user-verified text, header, and strikethrough correction rules.
public class CorrectionMemoryService
{
    private readonly AppDbContext _db;

    public CorrectionMemoryService(AppDbContext db)
    {
        _db = db;
    }

    public static void EnsureSchemaAndSeed(AppDbContext db)
    {
        db.Database.ExecuteSqlRaw(@"
            CREATE TABLE IF NOT EXISTS ""CorrectionRules"" (
                ""Id"" INTEGER NOT NULL CONSTRAINT ""PK_CorrectionRules"" PRIMARY KEY AUTOINCREMENT,
                ""RuleType"" INTEGER NOT NULL DEFAULT 0,
                ""ColumnFilter"" TEXT NULL,
                ""FindText"" TEXT NOT NULL,
                ""ReplaceWith"" TEXT NULL,
                ""Enabled"" INTEGER NOT NULL DEFAULT 1,
                ""IsAutoLearned"" INTEGER NOT NULL DEFAULT 0,
                ""HitCount"" INTEGER NOT NULL DEFAULT 0,
                ""CreatedAtUtc"" TEXT NOT NULL,
                ""LastAppliedAtUtc"" TEXT NULL
            );");

        var existingCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var conn = db.Database.GetDbConnection();
        bool openedHere = conn.State != System.Data.ConnectionState.Open;
        if (openedHere) conn.Open();
        try
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA table_info(\"CorrectionRules\");";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    if (!reader.IsDBNull(1)) existingCols.Add(reader.GetString(1));
                }
            }
            if (!existingCols.Contains("IsAutoLearned"))
                db.Database.ExecuteSqlRaw(@"ALTER TABLE ""CorrectionRules"" ADD COLUMN ""IsAutoLearned"" INTEGER NOT NULL DEFAULT 0;");
            if (!existingCols.Contains("LastAppliedAtUtc"))
                db.Database.ExecuteSqlRaw(@"ALTER TABLE ""CorrectionRules"" ADD COLUMN ""LastAppliedAtUtc"" TEXT NULL;");
        }
        finally
        {
            if (openedHere) conn.Close();
        }

        var now = DateTime.UtcNow;
        var seedRules = new List<CorrectionRule>
        {
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = "Material", FindText = "Plug NPT", ReplaceWith = "Plug-NPT", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "QatarEnergy.", ReplaceWith = "Qatar Energy.", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "DBB G10mm", ReplaceWith = "DBB G 10mm", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ForcePlain, ColumnFilter = null, FindText = "To be provided later", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ForcePlain, ColumnFilter = "Remarks", FindText = "Newly added", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.DeletedRowKeyword, ColumnFilter = "Remarks", FindText = "Deleted", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "18. CBT TO DIRECTLY TERMINATE", ReplaceWith = "18. L&T TO DIRECTLY TERMINATE", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "REQUIREMENTS OF SAES-L-105 AND SAES-L-108.", ReplaceWith = "REQUIREMENTS OF SAES-L-132 AND SAES-L-105.", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "27.BOPB ELEVATION TOLERANCE", ReplaceWith = "27.BOBP ELEVATION TOLERANCE", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "DAMMAM-31492", ReplaceWith = "DAMMAM-31421", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "DAMMAM31421", ReplaceWith = "DAMMAM-31421", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "CR: 2050014525", ReplaceWith = "CR: 2050004215/008", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "CR 2050004215/008", ReplaceWith = "CR: 2050004215/008", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "INDUSTRIAL LICENSE NO. 1175/S", ReplaceWith = "INDUSTRIAL LICENCE NO. 1175/S", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "(305x102H)", ReplaceWith = "(305Wx102H)", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "(229x102H)", ReplaceWith = "(229Wx102H)", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "(457x102H)", ReplaceWith = "(457Wx102H)", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "TE IN DETAILS", ReplaceWith = "TIE IN DETAILS", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "EVEL GAUGE", ReplaceWith = "LEVEL GAUGE", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "EVEL TRANSMITTER", ReplaceWith = "LEVEL TRANSMITTER", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "TRANSMITEER", ReplaceWith = "TRANSMITTER", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "X-VA UE", ReplaceWith = "X-VALUE", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "Z-VA UE", ReplaceWith = "Z-VALUE", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "ASCET- O5", ReplaceWith = "ASCE 7-05", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "ASCET-05", ReplaceWith = "ASCE 7-05", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "SAES-L- 132", ReplaceWith = "SAES-L-132", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "TYPÉ E OR'S", ReplaceWith = "TYPE E OR S", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "(3O MM)", ReplaceWith = "(30 MM)", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "(35O MPA", ReplaceWith = "(350 MPA", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "MADE'FROM", ReplaceWith = "MADE FROM", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "1OO%", ReplaceWith = "100%", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "1O0%", ReplaceWith = "100%", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "SHLL BE", ReplaceWith = "SHALL BE", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "6mM2", ReplaceWith = "6MM2", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "12ODEG", ReplaceWith = "120DEG", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "DW-OO11", ReplaceWith = "DW-0011", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "LENT OR THERWISE", ReplaceWith = "LENT OR OTHERWISE", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "16-10-2024]", ReplaceWith = "16-10-2024", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "JI ZAMIL STEEL", ReplaceWith = "ZAMIL STEEL", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "Wieght (Kg/MTR)", ReplaceWith = "Weight (Kg/MTR)", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "TotalWieght (Kg)", ReplaceWith = "Total Weight (Kg)", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "LLEVEL ", ReplaceWith = "LEVEL ", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "YELD STRENGTH", ReplaceWith = "YIELD STRENGTH", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "FIPE FOR COLUMNS", ReplaceWith = "PIPE FOR COLUMNS", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "100% JT INSPECTED", ReplaceWith = "100% UT INSPECTED", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "OF SAFELY", ReplaceWith = "OF SAFETY", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "LIMIT SIALES", ReplaceWith = "LIMIT STATES", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "TOP COAI", ReplaceWith = "TOP COAT", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "FE.D OF", ReplaceWith = "FIELD OF", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "STANCIION", ReplaceWith = "STANCHION", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "CANORY", ReplaceWith = "CANOPY", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "JUNCTION BOQ FRAMES", ReplaceWith = "JUNCTION BOX FRAMES", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "THERMSE DISPOSED", ReplaceWith = "OTHERWISE DISPOSED", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "10 x 25 sq.mm", ReplaceWith = "1C x 25 sq.mm", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "° F", ReplaceWith = "°F", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.ReplaceText, ColumnFilter = null, FindText = "° C", ReplaceWith = "°C", Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.MergeAndCenterBlock, ColumnFilter = null, FindText = "TIE IN DETAILS", ReplaceWith = null, Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.MergeAndCenterBlock, ColumnFilter = null, FindText = "ALLOWABLE LOADS", ReplaceWith = null, Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.MergeAndCenterBlock, ColumnFilter = null, FindText = "FORCES(KN)", ReplaceWith = null, Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.MergeAndCenterBlock, ColumnFilter = null, FindText = "LOADS(KN)", ReplaceWith = null, Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.MergeAndCenterBlock, ColumnFilter = null, FindText = "MOMENTS(KN-m)", ReplaceWith = null, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.MergeAndCenterBlock, ColumnFilter = null, FindText = "MOMENTS(KNm)", ReplaceWith = null, Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.MergeAndCenterBlock, ColumnFilter = null, FindText = "BILL OF MATERIAL", ReplaceWith = null, Enabled = true, CreatedAtUtc = now },
            new() { RuleType = CorrectionRuleType.MergeAndCenterBlock, ColumnFilter = null, FindText = "GENERAL NOTES:-", ReplaceWith = null, Enabled = true, CreatedAtUtc = now }
        };

        var existingKeys = db.CorrectionRules
            .AsNoTracking()
            .Select(r => new { r.RuleType, r.FindText })
            .ToList()
            .Select(r => (r.RuleType, (r.FindText ?? string.Empty).Trim()))
            .ToHashSet();

        var missingSeeds = seedRules
            .Where(s => !existingKeys.Contains((s.RuleType, s.FindText.Trim())))
            .ToList();

        if (missingSeeds.Count > 0)
        {
            db.CorrectionRules.AddRange(missingSeeds);
            db.SaveChanges();
        }
    }

    public Task<List<CorrectionRule>> GetAllRulesAsync(CancellationToken cancellationToken = default) =>
        _db.CorrectionRules.OrderByDescending(r => r.Id).ToListAsync(cancellationToken);

    public async Task<int> ApplyEnabledRulesAsync(IList<PdfPageContent> pages, CancellationToken cancellationToken = default)
    {
        var rules = await _db.CorrectionRules
            .Where(r => r.Enabled)
            .OrderBy(r => r.Id)
            .ToListAsync(cancellationToken);

        int hits = ApplyRules(pages, rules);
        if (hits > 0)
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        return hits;
    }

    public static int ApplyRules(IList<PdfPageContent> pages, IReadOnlyList<CorrectionRule> rules)
    {
        if (pages == null || pages.Count == 0 || rules == null || rules.Count == 0)
            return 0;

        var activeRules = rules.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.FindText)).ToList();
        if (activeRules.Count == 0) return 0;

        int totalHits = 0;

        foreach (var page in pages)
        {
            if (page.TableRows == null || page.TableRows.Count == 0) continue;

            bool pageModified = false;

            foreach (var rule in activeRules)
            {
                var headers = page.TableRows.Count > 0 ? page.TableRows[0] : new List<string>();

                bool ColumnMatches(int colIdx)
                {
                    if (string.IsNullOrWhiteSpace(rule.ColumnFilter)) return true;
                    var filter = rule.ColumnFilter.Trim();
                    if (colIdx < headers.Count && !string.IsNullOrWhiteSpace(headers[colIdx]) &&
                        headers[colIdx].Replace("~~", "").Contains(filter, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                    // Also allow explicit column-index syntax like "Col 2" or "C2" or "#2" (1-based)
                    var colIdxMatch = Regex.Match(filter, @"^(?:col(?:umn)?\s*|c|#)(\d+)$", RegexOptions.IgnoreCase);
                    if (colIdxMatch.Success && int.TryParse(colIdxMatch.Groups[1].Value, out int oneBased) && oneBased - 1 == colIdx)
                    {
                        return true;
                    }
                    return false;
                }

                if (rule.RuleType >= CorrectionRuleType.MergeCells)
                {
                    int formatHits = ApplyMergeOrAlignRule(page, headers, rule, ColumnMatches);
                    if (formatHits > 0)
                    {
                        rule.HitCount += formatHits;
                        rule.LastAppliedAtUtc = DateTime.UtcNow;
                        totalHits += formatHits;
                    }
                    continue;
                }

                if (rule.RuleType >= CorrectionRuleType.MoveRowUp)
                {
                    int moveHits = ApplyMoveRule(page.TableRows, headers, rule, ColumnMatches);
                    if (moveHits > 0)
                    {
                        rule.HitCount += moveHits;
                        rule.LastAppliedAtUtc = DateTime.UtcNow;
                        totalHits += moveHits;
                        pageModified = true;
                    }
                    continue;
                }

                if (rule.RuleType == CorrectionRuleType.RenameHeader)
                {
                    for (int c = 0; c < headers.Count; c++)
                    {
                        if (!ColumnMatches(c) || string.IsNullOrEmpty(headers[c])) continue;
                        var replaced = ReplacePreservingPlain(headers[c], rule.FindText, rule.ReplaceWith ?? string.Empty);
                        if (replaced != headers[c])
                        {
                            headers[c] = PdfPigStrikethroughService.NormalizeCellText(replaced);
                            rule.HitCount++;
                            totalHits++;
                            pageModified = true;
                        }
                    }
                    continue;
                }

                int startRow = page.TableRows.Count > 1 ? 1 : 0;
                for (int r = startRow; r < page.TableRows.Count; r++)
                {
                    var row = page.TableRows[r];
                    if (row == null) continue;

                    if (rule.RuleType == CorrectionRuleType.DeletedRowKeyword)
                    {
                        bool triggerFound = false;
                        for (int c = 0; c < row.Count; c++)
                        {
                            if (!ColumnMatches(c)) continue;
                            if (ContainsKeyword(row[c], rule.FindText))
                            {
                                triggerFound = true;
                                break;
                            }
                        }

                        if (!triggerFound) continue;

                        for (int c = 0; c < row.Count; c++)
                        {
                            if (c < headers.Count && headers[c].Contains("Remark", StringComparison.OrdinalIgnoreCase))
                            {
                                var cleanRem = PdfPigStrikethroughService.NormalizeCellText(row[c].Replace("~~", ""));
                                if (cleanRem != row[c])
                                {
                                    row[c] = cleanRem;
                                    pageModified = true;
                                }
                                continue;
                            }

                            var cell = row[c];
                            if (string.IsNullOrWhiteSpace(cell) || !Regex.IsMatch(cell, @"[A-Za-z0-9]")) continue;
                            if (!cell.Contains("~~"))
                            {
                                row[c] = PdfPigStrikethroughService.NormalizeCellText($"~~{cell.Trim()}~~");
                                rule.HitCount++;
                                totalHits++;
                                pageModified = true;
                            }
                        }
                        continue;
                    }

                    for (int c = 0; c < row.Count; c++)
                    {
                        if (!ColumnMatches(c) || string.IsNullOrWhiteSpace(row[c])) continue;
                        var orig = row[c];
                        string updated = orig;

                        switch (rule.RuleType)
                        {
                            case CorrectionRuleType.ReplaceText:
                                updated = ReplacePreservingPlain(orig, rule.FindText, rule.ReplaceWith ?? string.Empty);
                                break;
                            case CorrectionRuleType.ForcePlain:
                                if (orig.Contains("~~") && ContainsKeyword(orig, rule.FindText))
                                {
                                    updated = orig.Replace("~~", "");
                                }
                                break;
                            case CorrectionRuleType.ForceStrike:
                                if (!orig.Contains("~~") && Regex.IsMatch(orig, @"[A-Za-z0-9]") && ContainsKeyword(orig, rule.FindText))
                                {
                                    updated = $"~~{orig.Trim()}~~";
                                }
                                break;
                        }

                        if (updated != orig)
                        {
                            row[c] = PdfPigStrikethroughService.NormalizeCellText(updated);
                            rule.HitCount++;
                            totalHits++;
                            pageModified = true;
                        }
                    }
                }
            }

            if (pageModified)
            {
                var sb = new StringBuilder();
                foreach (var row in page.TableRows)
                {
                    int last = row.FindLastIndex(c => !string.IsNullOrWhiteSpace(c));
                    if (last >= 0) sb.AppendLine(string.Join(" | ", row.Take(last + 1)));
                }
                page.Content = sb.ToString().Trim();
            }

            ApplyDefaultGroupHeaderMerges(page);
        }

        return totalHits;
    }

    private static bool ContainsKeyword(string cellText, string findText)
    {
        var plain = cellText.Replace("~~", "").Trim();
        var needle = findText.Trim();
        if (string.IsNullOrEmpty(plain) || string.IsNullOrEmpty(needle)) return false;
        return needle.Length <= 3
            ? plain.Equals(needle, StringComparison.OrdinalIgnoreCase)
            : plain.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    private static string ReplacePreservingPlain(string cellText, string findText, string replaceWith)
    {
        if (cellText.Contains(findText, StringComparison.Ordinal))
        {
            return ReplaceWithBoundaryGuard(cellText, findText, replaceWith);
        }

        // Also match if findText wasn't found because ~~...~~ split part of the text
        var stripped = cellText.Replace("~~", "");
        if (!stripped.Contains(findText, StringComparison.Ordinal))
        {
            return cellText;
        }

        var replaced = ReplaceWithBoundaryGuard(stripped, findText, replaceWith);
        if (replaced == stripped) return cellText;

        bool wholeStruck = cellText.Trim().StartsWith("~~") && cellText.Trim().EndsWith("~~") && !string.IsNullOrWhiteSpace(replaced);
        return wholeStruck ? $"~~{replaced.Trim()}~~" : replaced;
    }

    private static string ReplaceWithBoundaryGuard(string input, string findText, string replaceWith)
    {
        // Guard prefix-extension rules (e.g. "EVEL GAUGE" -> "LEVEL GAUGE") so they never double-prefix
        // an already-valid or double-lettered token ("LEVEL GAUGE" -> "LLEVEL GAUGE") mid-word.
        if (!string.IsNullOrEmpty(replaceWith) &&
            replaceWith.Contains(findText, StringComparison.Ordinal) &&
            findText.Length > 0 &&
            char.IsLetterOrDigit(findText[0]))
        {
            string pattern = $@"(?<![A-Za-z0-9]){Regex.Escape(findText)}";
            return Regex.Replace(input, pattern, replaceWith.Replace("$", "$$"));
        }

        return input.Replace(findText, replaceWith, StringComparison.Ordinal);
    }

    private static int ParseStepCount(string? replaceWith)
    {
        return int.TryParse(replaceWith?.Trim(), out int steps) && steps > 0 ? steps : 1;
    }

    private static bool CellMatchesRule(string cellText, CorrectionRule rule)
    {
        if (string.IsNullOrWhiteSpace(cellText)) return false;
        var needle = rule.FindText.Trim();
        if (needle == "*" && !string.IsNullOrWhiteSpace(rule.ColumnFilter))
        {
            return true;
        }
        return ContainsKeyword(cellText, rule.FindText);
    }

    private static int ApplyMoveRule(
        List<List<string>> rows,
        List<string> headers,
        CorrectionRule rule,
        Func<int, bool> columnMatches)
    {
        if (rows.Count == 0) return 0;

        int maxCols = rows.Max(r => r?.Count ?? 0);
        if (maxCols == 0) return 0;

        foreach (var row in rows)
        {
            if (row == null) continue;
            while (row.Count < maxCols) row.Add(string.Empty);
        }

        int steps = ParseStepCount(rule.ReplaceWith);
        int hits = 0;

        switch (rule.RuleType)
        {
            case CorrectionRuleType.MoveRowUp:
            case CorrectionRuleType.MoveRowDown:
            {
                bool isUp = rule.RuleType == CorrectionRuleType.MoveRowUp;
                var movedRows = new HashSet<List<string>>(ReferenceEqualityComparer.Instance);
                int r = isUp ? 0 : rows.Count - 1;
                while (isUp ? r < rows.Count : r >= 0)
                {
                    var row = rows[r];
                    if (row != null && !movedRows.Contains(row))
                    {
                        bool matched = false;
                        for (int c = 0; c < row.Count; c++)
                        {
                            if (columnMatches(c) && CellMatchesRule(row[c], rule))
                            {
                                matched = true;
                                break;
                            }
                        }

                        if (matched)
                        {
                            int targetR = isUp
                                ? Math.Max(0, r - steps)
                                : Math.Min(rows.Count - 1, r + steps);
                            if (targetR != r)
                            {
                                rows.RemoveAt(r);
                                rows.Insert(targetR, row);
                                movedRows.Add(row);
                                hits++;
                                if (!isUp) r--;
                                continue;
                            }
                        }
                    }
                    r += isUp ? 1 : -1;
                }
                break;
            }

            case CorrectionRuleType.MoveColumnLeft:
            case CorrectionRuleType.MoveColumnRight:
            {
                if (maxCols <= 1) break;
                bool isLeft = rule.RuleType == CorrectionRuleType.MoveColumnLeft;
                bool wildcardFilter = rule.FindText.Trim() == "*" && !string.IsNullOrWhiteSpace(rule.ColumnFilter);

                var matchingCols = new HashSet<int>();
                for (int c = 0; c < maxCols; c++)
                {
                    if (!columnMatches(c)) continue;
                    if (wildcardFilter ||
                        (c < headers.Count && ContainsKeyword(headers[c], rule.FindText)) ||
                        rows.Any(row => row != null && c < row.Count && ContainsKeyword(row[c], rule.FindText)))
                    {
                        matchingCols.Add(c);
                    }
                }

                if (matchingCols.Count == 0) break;

                var colOrder = Enumerable.Range(0, maxCols).ToList();
                var movedColIds = new HashSet<int>();
                int pos = isLeft ? 0 : colOrder.Count - 1;
                while (isLeft ? pos < colOrder.Count : pos >= 0)
                {
                    int colId = colOrder[pos];
                    if (matchingCols.Contains(colId) && !movedColIds.Contains(colId))
                    {
                        int targetPos = isLeft
                            ? Math.Max(0, pos - steps)
                            : Math.Min(colOrder.Count - 1, pos + steps);
                        if (targetPos != pos)
                        {
                            colOrder.RemoveAt(pos);
                            colOrder.Insert(targetPos, colId);
                            movedColIds.Add(colId);
                            hits++;
                            if (!isLeft) pos--;
                            continue;
                        }
                    }
                    pos += isLeft ? 1 : -1;
                }

                if (hits > 0)
                {
                    for (int r = 0; r < rows.Count; r++)
                    {
                        if (rows[r] == null) continue;
                        rows[r] = colOrder.Select(idx => rows[r][idx]).ToList();
                    }
                }
                break;
            }

            case CorrectionRuleType.MoveCellUp:
            case CorrectionRuleType.MoveCellDown:
            {
                if (rows.Count <= 1) break;
                bool isUp = rule.RuleType == CorrectionRuleType.MoveCellUp;
                var wasAlreadyEmpty = rows.Select(r => r == null || r.All(string.IsNullOrWhiteSpace)).ToList();
                var movedTargets = new HashSet<(int R, int C)>();

                int start = isUp ? 0 : rows.Count - 1;
                int end = isUp ? rows.Count : -1;
                int delta = isUp ? 1 : -1;

                for (int r = start; r != end; r += delta)
                {
                    var row = rows[r];
                    if (row == null) continue;

                    int targetR = isUp
                        ? Math.Max(0, r - steps)
                        : Math.Min(rows.Count - 1, r + steps);
                    if (targetR == r || rows[targetR] == null) continue;

                    for (int c = 0; c < maxCols; c++)
                    {
                        if (movedTargets.Contains((r, c)) || !columnMatches(c) || !CellMatchesRule(row[c], rule))
                        {
                            continue;
                        }

                        var src = row[c].Trim();
                        var dest = rows[targetR][c].Trim();
                        rows[targetR][c] = string.IsNullOrWhiteSpace(dest)
                            ? PdfPigStrikethroughService.NormalizeCellText(src)
                            : PdfPigStrikethroughService.NormalizeCellText(isUp ? $"{dest} {src}" : $"{src} {dest}");
                        row[c] = string.Empty;
                        movedTargets.Add((targetR, c));
                        hits++;
                    }
                }

                if (hits > 0 && rows.Count > 1)
                {
                    for (int r = rows.Count - 1; r >= 0 && rows.Count > 1; r--)
                    {
                        if (!wasAlreadyEmpty[r] && rows[r] != null && rows[r].All(string.IsNullOrWhiteSpace))
                        {
                            rows.RemoveAt(r);
                        }
                    }
                }
                break;
            }

            case CorrectionRuleType.MoveCellLeft:
            case CorrectionRuleType.MoveCellRight:
            {
                if (maxCols <= 1) break;
                bool isLeft = rule.RuleType == CorrectionRuleType.MoveCellLeft;

                for (int r = 0; r < rows.Count; r++)
                {
                    var row = rows[r];
                    if (row == null) continue;
                    var movedCols = new HashSet<int>();

                    int startC = isLeft ? 0 : maxCols - 1;
                    int endC = isLeft ? maxCols : -1;
                    int deltaC = isLeft ? 1 : -1;

                    for (int c = startC; c != endC; c += deltaC)
                    {
                        if (movedCols.Contains(c) || !columnMatches(c) || !CellMatchesRule(row[c], rule))
                        {
                            continue;
                        }

                        int targetC = isLeft
                            ? Math.Max(0, c - steps)
                            : Math.Min(maxCols - 1, c + steps);
                        if (targetC == c) continue;

                        var src = row[c].Trim();
                        var dest = row[targetC].Trim();
                        row[targetC] = string.IsNullOrWhiteSpace(dest)
                            ? PdfPigStrikethroughService.NormalizeCellText(src)
                            : PdfPigStrikethroughService.NormalizeCellText(isLeft ? $"{dest} {src}" : $"{src} {dest}");
                        row[c] = string.Empty;
                        movedCols.Add(targetC);
                        hits++;
                    }
                }
                break;
            }
        }

        return hits;
    }

    private static int ApplyMergeOrAlignRule(
        PdfPageContent page,
        List<string> headers,
        CorrectionRule rule,
        Func<int, bool> columnMatches)
    {
        var rows = page.TableRows;
        if (rows == null || rows.Count == 0) return 0;

        page.MergedRanges ??= new List<MergedCellRange>();
        page.CenteredColumns ??= new List<int>();
        page.CenteredRows ??= new List<int>();

        int maxCols = rows.Max(r => r?.Count ?? 0);
        if (maxCols == 0) return 0;

        int hits = 0;

        if (rule.RuleType == CorrectionRuleType.CenterAlignColumn)
        {
            int headerSearchLimit = Math.Min(rows.Count, 8);
            for (int c = 0; c < maxCols; c++)
            {
                bool headerMatch = Enumerable.Range(0, headerSearchLimit)
                    .Any(r => c < rows[r].Count && ContainsKeyword(rows[r][c], rule.FindText));
                bool filterMatch = columnMatches(c) && (headerMatch || rule.FindText.Trim() == "*");
                if (headerMatch || filterMatch)
                {
                    if (!page.CenteredColumns.Contains(c))
                    {
                        page.CenteredColumns.Add(c);
                        hits++;
                    }
                }
            }
            return hits;
        }

        if (rule.RuleType == CorrectionRuleType.CenterAlignRow)
        {
            for (int r = 0; r < rows.Count; r++)
            {
                var row = rows[r];
                if (row == null) continue;
                bool matched = false;
                for (int c = 0; c < row.Count; c++)
                {
                    if (columnMatches(c) && CellMatchesRule(row[c], rule))
                    {
                        matched = true;
                        break;
                    }
                }
                if (matched && !page.CenteredRows.Contains(r))
                {
                    page.CenteredRows.Add(r);
                    hits++;
                }
            }
            return hits;
        }

        // MergeCells or MergeAndCenterBlock
        bool centerAlign = rule.RuleType == CorrectionRuleType.MergeAndCenterBlock;
        int explicitSpan = int.TryParse(rule.ReplaceWith?.Trim(), out int s) && s > 1 ? s : 0;

        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            if (row == null) continue;
            for (int c = 0; c < row.Count; c++)
            {
                if (!columnMatches(c) || !CellMatchesRule(row[c], rule)) continue;

                // Optional explicit "join:N" syntax merges adjacent populated tokens into one cell
                if (rule.ReplaceWith?.StartsWith("join:", StringComparison.OrdinalIgnoreCase) == true &&
                    int.TryParse(rule.ReplaceWith.AsSpan(5), out int joinCount) && joinCount > 1)
                {
                    var parts = new List<string>();
                    for (int k = c; k < Math.Min(row.Count, c + joinCount); k++)
                    {
                        if (!string.IsNullOrWhiteSpace(row[k])) parts.Add(row[k].Trim());
                        if (k > c) row[k] = string.Empty;
                    }
                    row[c] = PdfPigStrikethroughService.NormalizeCellText(string.Join(" ", parts));
                }

                int span = explicitSpan;
                if (span <= 1)
                {
                    span = 1;
                    while (c + span < row.Count && string.IsNullOrWhiteSpace(row[c + span]))
                    {
                        span++;
                    }
                }
                else
                {
                    span = Math.Min(span, row.Count - c);
                }

                if (span > 1 || centerAlign)
                {
                    UpsertMergedRange(page.MergedRanges, new MergedCellRange(r, c, 1, Math.Max(1, span), centerAlign));
                    if (centerAlign && row.Count(cell => !string.IsNullOrWhiteSpace(cell)) == 1 && !page.CenteredRows.Contains(r))
                    {
                        page.CenteredRows.Add(r);
                    }
                    hits++;
                }
            }
        }

        return hits;
    }

    private static void UpsertMergedRange(List<MergedCellRange> list, MergedCellRange range)
    {
        int existingIdx = list.FindIndex(m => m.Row == range.Row && m.Col == range.Col);
        if (existingIdx >= 0)
        {
            var prev = list[existingIdx];
            list[existingIdx] = new MergedCellRange(
                range.Row,
                range.Col,
                Math.Max(prev.RowSpan, range.RowSpan),
                Math.Max(prev.ColSpan, range.ColSpan),
                prev.CenterAlign || range.CenterAlign);
        }
        else
        {
            list.Add(range);
        }
    }

    public static void ApplyDefaultGroupHeaderMerges(PdfPageContent page)
    {
        var rows = page?.TableRows;
        if (page == null || rows == null || rows.Count < 4) return;
        int maxCols = rows.Max(r => r?.Count ?? 0);
        if (maxCols < 4) return;

        page.MergedRanges ??= new List<MergedCellRange>();
        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            if (row == null) continue;
            for (int c = 0; c < row.Count; c++)
            {
                var cell = row[c]?.Replace("~~", "").Trim();
                if (string.IsNullOrWhiteSpace(cell)) continue;

                bool looksLikeGroupBanner =
                    cell.Equals("ALLOWABLE LOADS", StringComparison.OrdinalIgnoreCase) ||
                    cell.Equals("LOADS(KN)", StringComparison.OrdinalIgnoreCase) ||
                    cell.Equals("LOADS (KN)", StringComparison.OrdinalIgnoreCase) ||
                    cell.Equals("MOMENTS(KN-m)", StringComparison.OrdinalIgnoreCase) ||
                    cell.Equals("MOMENTS(KNm)", StringComparison.OrdinalIgnoreCase) ||
                    cell.Equals("BILL OF MATERIAL", StringComparison.OrdinalIgnoreCase) ||
                    cell.Equals("TIE IN DETAILS", StringComparison.OrdinalIgnoreCase) ||
                    cell.Equals("TE IN DETAILS", StringComparison.OrdinalIgnoreCase) ||
                    cell.Equals("GENERAL NOTES:-", StringComparison.OrdinalIgnoreCase);
                if (!looksLikeGroupBanner) continue;

                int span = 1;
                while (c + span < row.Count && string.IsNullOrWhiteSpace(row[c + span]))
                {
                    span++;
                }
                if (span >= 2)
                {
                    UpsertMergedRange(page.MergedRanges, new MergedCellRange(r, c, 1, span, CenterAlign: true));
                }
            }
        }
    }

    /// <summary>
    /// Automatically learns a reusable CorrectionRule from an inline manual cell edit.
    /// Extracts tight localized phrase diffs so one edit fixes matching cells on future PDFs cleanly.
    /// </summary>
    public async Task<CorrectionRule?> LearnFromCellEditAsync(
        string? columnFilter,
        string oldValue,
        string newValue,
        CorrectionRuleType ruleType = CorrectionRuleType.ReplaceText,
        string? explicitFind = null,
        string? explicitReplace = null,
        CancellationToken cancellationToken = default)
    {
        string findText = (explicitFind ?? oldValue ?? string.Empty).Replace("~~", "").Trim();
        string replaceText = (explicitReplace ?? newValue ?? string.Empty).Replace("~~", "").Trim();

        if (ruleType == CorrectionRuleType.ReplaceText)
        {
            var (tightFind, tightReplace) = ComputeTightPhraseDiff(findText, replaceText);
            findText = tightFind;
            replaceText = tightReplace;
        }

        if (!IsSafeAutoLearnedRule(ruleType, findText, replaceText))
        {
            return null;
        }

        var normalizedCol = string.IsNullOrWhiteSpace(columnFilter) ? null : columnFilter.Trim();
        var existing = await _db.CorrectionRules.FirstOrDefaultAsync(r =>
            r.RuleType == ruleType &&
            r.FindText == findText &&
            r.ColumnFilter == normalizedCol, cancellationToken);

        var now = DateTime.UtcNow;
        if (existing != null)
        {
            existing.ReplaceWith = replaceText;
            existing.Enabled = true;
            existing.HitCount++;
            existing.LastAppliedAtUtc = now;
            await _db.SaveChangesAsync(cancellationToken);
            return existing;
        }

        var created = new CorrectionRule
        {
            RuleType = ruleType,
            ColumnFilter = normalizedCol,
            FindText = findText,
            ReplaceWith = ruleType is CorrectionRuleType.ForcePlain or CorrectionRuleType.ForceStrike or CorrectionRuleType.CenterAlignRow or CorrectionRuleType.CenterAlignColumn
                ? null
                : replaceText,
            Enabled = true,
            IsAutoLearned = true,
            HitCount = 1,
            CreatedAtUtc = now,
            LastAppliedAtUtc = now
        };
        _db.CorrectionRules.Add(created);
        await _db.SaveChangesAsync(cancellationToken);
        return created;
    }

    /// <summary>
    /// Compares Local vs AI-refined pages and automatically learns verified OCR substitution rules into CorrectionMemory.
    /// </summary>
    public Task<int> LearnFromComparisonAsync(
        IList<PdfPageContent> localPages,
        IList<PdfPageContent> improvedPages,
        CancellationToken cancellationToken = default)
    {
        var candidates = ExtractLearnedRulesFromComparison(localPages, improvedPages);
        return SaveLearnedRulesAsync(candidates, cancellationToken);
    }

    public async Task<int> SaveLearnedRulesAsync(
        IReadOnlyList<CorrectionRule>? candidates,
        CancellationToken cancellationToken = default)
    {
        if (candidates == null || candidates.Count == 0) return 0;

        int addedOrUpdated = 0;
        var now = DateTime.UtcNow;
        foreach (var cand in candidates)
        {
            if (cand == null || string.IsNullOrWhiteSpace(cand.FindText)) continue;
            var existing = await _db.CorrectionRules.FirstOrDefaultAsync(r =>
                r.RuleType == cand.RuleType &&
                r.FindText == cand.FindText &&
                r.ColumnFilter == cand.ColumnFilter, cancellationToken);
            if (existing != null)
            {
                existing.HitCount++;
                existing.LastAppliedAtUtc = now;
                addedOrUpdated++;
                continue;
            }

            _db.CorrectionRules.Add(new CorrectionRule
            {
                RuleType = cand.RuleType,
                ColumnFilter = cand.ColumnFilter,
                FindText = cand.FindText,
                ReplaceWith = cand.ReplaceWith,
                IsAutoLearned = true,
                Enabled = true,
                HitCount = Math.Max(1, cand.HitCount),
                CreatedAtUtc = now,
                LastAppliedAtUtc = now
            });
            addedOrUpdated++;
        }

        if (addedOrUpdated > 0)
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        return addedOrUpdated;
    }

    public static List<CorrectionRule> ExtractLearnedRulesFromComparison(
        IList<PdfPageContent> localPages,
        IList<PdfPageContent> improvedPages)
    {
        var learned = new List<CorrectionRule>();
        if (localPages == null || improvedPages == null) return learned;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int pageCount = Math.Min(localPages.Count, improvedPages.Count);
        for (int p = 0; p < pageCount; p++)
        {
            var localRows = localPages[p]?.TableRows;
            var aiRows = improvedPages[p]?.TableRows;
            if (localRows == null || aiRows == null || localRows.Count == 0 || aiRows.Count == 0) continue;

            var aiHeaders = aiRows[0];
            for (int r = 0; r < localRows.Count; r++)
            {
                var lRow = localRows[r];
                if (lRow == null) continue;
                var lLine = string.Join(" ", lRow.Where(c => !string.IsNullOrWhiteSpace(c))).Replace("~~", "").Trim();
                if (lLine.Length < 4) continue;

                // Find best matching row in AI output within nearby window
                int searchFrom = Math.Max(0, r - 4);
                int searchTo = Math.Min(aiRows.Count - 1, r + 4);
                List<string>? bestAiRow = null;
                double bestRowSim = 0;

                for (int ar = searchFrom; ar <= searchTo; ar++)
                {
                    var aRow = aiRows[ar];
                    if (aRow == null) continue;
                    var aLine = string.Join(" ", aRow.Where(c => !string.IsNullOrWhiteSpace(c))).Replace("~~", "").Trim();
                    double sim = ComputeNormalizedSimilarity(lLine, aLine);
                    if (sim > bestRowSim)
                    {
                        bestRowSim = sim;
                        bestAiRow = aRow;
                    }
                }

                if (bestAiRow == null || bestRowSim < 0.72) continue;

                for (int c = 0; c < Math.Min(lRow.Count, bestAiRow.Count); c++)
                {
                    var lc = (lRow[c] ?? string.Empty).Replace("~~", "").Trim();
                    var ac = (bestAiRow[c] ?? string.Empty).Replace("~~", "").Trim();
                    if (string.IsNullOrEmpty(lc) || string.IsNullOrEmpty(ac) || lc == ac) continue;

                    double cellSim = ComputeNormalizedSimilarity(lc, ac);
                    if (cellSim < 0.68 || cellSim >= 0.999) continue;

                    var (findPhrase, replacePhrase) = ComputeTightPhraseDiff(lc, ac);
                    if (!IsSafeAutoLearnedRule(CorrectionRuleType.ReplaceText, findPhrase, replacePhrase)) continue;

                    string? colFilter = c < aiHeaders.Count && !string.IsNullOrWhiteSpace(aiHeaders[c]) && aiHeaders[c].Length <= 40
                        ? aiHeaders[c].Replace("~~", "").Trim()
                        : null;

                    var dedupKey = $"{colFilter}|{findPhrase}->{replacePhrase}";
                    if (!seen.Add(dedupKey)) continue;

                    learned.Add(new CorrectionRule
                    {
                        RuleType = CorrectionRuleType.ReplaceText,
                        ColumnFilter = colFilter,
                        FindText = findPhrase,
                        ReplaceWith = replacePhrase,
                        IsAutoLearned = true,
                        Enabled = true,
                        HitCount = 1
                    });
                }
            }
        }

        return learned;
    }

    internal static (string Find, string Replace) ComputeTightPhraseDiff(string oldText, string newText)
    {
        if (string.IsNullOrEmpty(oldText) || string.IsNullOrEmpty(newText) || oldText == newText)
        {
            return (oldText, newText);
        }

        var oldWords = oldText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var newWords = newText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int prefix = 0;
        while (prefix < oldWords.Length && prefix < newWords.Length && oldWords[prefix] == newWords[prefix])
        {
            prefix++;
        }

        int suffix = 0;
        while (suffix < oldWords.Length - prefix &&
               suffix < newWords.Length - prefix &&
               oldWords[oldWords.Length - 1 - suffix] == newWords[newWords.Length - 1 - suffix])
        {
            suffix++;
        }

        var diffOld = string.Join(" ", oldWords.Skip(prefix).Take(oldWords.Length - prefix - suffix));
        var diffNew = string.Join(" ", newWords.Skip(prefix).Take(newWords.Length - prefix - suffix));

        // Expand slightly to 1 neighboring word if diff is very short (<= 5 chars) so short OCR fixes carry safe context
        if (diffOld.Length <= 5 && suffix > 0 && oldWords.Length <= 3)
        {
            diffOld = $"{diffOld} {oldWords[oldWords.Length - suffix]}".Trim();
            diffNew = $"{diffNew} {newWords[newWords.Length - suffix]}".Trim();
        }
        else if (diffOld.Length <= 5 && prefix > 0)
        {
            diffOld = $"{oldWords[prefix - 1]} {diffOld}".Trim();
            diffNew = $"{newWords[prefix - 1]} {diffNew}".Trim();
        }
        else if (diffOld.Length <= 5 && suffix > 0)
        {
            diffOld = $"{diffOld} {oldWords[oldWords.Length - suffix]}".Trim();
            diffNew = $"{diffNew} {newWords[newWords.Length - suffix]}".Trim();
        }

        if (string.IsNullOrWhiteSpace(diffOld) || string.IsNullOrWhiteSpace(diffNew))
        {
            return (oldText, newText);
        }

        return (diffOld, diffNew);
    }

    private static bool IsSafeAutoLearnedRule(CorrectionRuleType ruleType, string findText, string replaceText)
    {
        if (string.IsNullOrWhiteSpace(findText) || findText.Length > 120) return false;
        if (ruleType == CorrectionRuleType.ReplaceText || ruleType == CorrectionRuleType.RenameHeader)
        {
            if (string.IsNullOrWhiteSpace(replaceText) || replaceText.Length > 120 || findText == replaceText) return false;
            if (findText.Length < 3) return false;
            // Never auto-learn pure numeric swaps (e.g. changing 100 -> 200 across all rows)
            if (Regex.IsMatch(findText, @"^[\d\.\-\+/,\s]+$") && Regex.IsMatch(replaceText, @"^[\d\.\-\+/,\s]+$"))
                return false;
            // Never auto-learn one-off equipment/project tag IDs (e.g. TCE-004 -> TIE-004)
            if (Regex.IsMatch(findText.Trim(), @"^(?:TIE|TCE|SP|PG|PIT|PDIT|FIT|ZPEC|ZMCIP|ZS-PE)-[A-Z0-9\-]+$", RegexOptions.IgnoreCase))
                return false;
        }
        return true;
    }

    private static double ComputeNormalizedSimilarity(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0.0;
        if (a == b) return 1.0;
        int maxLen = Math.Max(a.Length, b.Length);
        if (maxLen > 240)
        {
            var tokensA = a.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var tokensB = b.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int shared = tokensA.Intersect(tokensB).Count();
            return (2.0 * shared) / Math.Max(1, tokensA.Count + tokensB.Count);
        }

        var prev = new int[b.Length + 1];
        var curr = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return 1.0 - (prev[b.Length] / (double)maxLen);
    }
}
