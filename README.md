# LT3 (`PdfSolverMvc`) — Ready-to-Use Engineering PDF & CAD Table Extractor

An all-in-one **.NET 11 ASP.NET Core MVC** web application for turning complex engineering PDFs into clean spreadsheets and Markdown tables — **no Python required, zero external database setup, runs out of the box.**

Built to handle:
- **Piping Material Specifications (PMS)** and multi-column datasheets (API 610 pump sheets, control specs)
- **Large A1/A0 Engineering & CAD Drawings** (multi-panel layout: `TIE IN DETAILS`, `ALLOWABLE LOADS`, `Cable Tray`, `BILL OF MATERIAL`, `GENERAL NOTES`, `REVISION` & `TITLE BLOCK`)
- **Crossed-out / Strikethrough Revisions** (`~~deleted text~~` detected from vector strokes, PDF annotations, and red/blue/dark pen pixels)
- **Scanned Pages & Embedded Images** (real `.png` logos/drawings placed directly inside Excel `.xlsx` cells and browser views)

---

## Quick Start (Ready to Use in 3 Steps)

### Prerequisites
- **[.NET 11 SDK](https://dotnet.microsoft.com/download)** (`11.0.100` or newer)

### 1. Clone & Open the Project
```bash
git clone https://github.com/Shivangiparmar10/LT3.git
cd LT3
```

### 2. Run the Web App Immediately
```bash
dotnet run --project PdfSolverMvc
```
The terminal shows the local URLs (by default `https://localhost:56199` / `http://localhost:56200` from `launchSettings.json`, or pass `--urls http://localhost:5050`).

Everything initializes automatically on first startup:
- Creates SQLite database `pdfsolver.db`
- Auto-migrates required columns
- Seeds **Correction Memory** engineering OCR & header alignment rules automatically

### 3. Run the Automated Tests
```bash
dotnet test PdfSolverMvc.sln
```
Includes **86 automated xUnit tests** covering `PdfPig`, `OpenCvSharp4`, `Sdcb.PaddleOCR`, CAD multi-panel extraction, OTSL VLM parsing, strikethrough rules, CSV/Excel/Markdown export, and Correction Memory.

---

## How Extraction Works (In Simple Words)

1. **Digital PDFs (`PdfPig`)**: Reads exact character `(X, Y)` coordinates, vector borders, and strike lines directly in C#.
   - Side-by-side datasheets → `PdfDatasheetExtractor`
   - Bordered specification tables → `PdfPigGridExtractor`
   - Large A1/A0 CAD drawings → `CadDrawingOcrExtractor` (vector borders + cropped `Sdcb.PaddleOCR` + borderless cell verification)
2. **Scanned Pages & Colored Strikes (`OpenCvSharp4` + `Sdcb.PaddleOCR`)**: Detects red/blue/black strikethrough lines in images, deskews tilted scans, and runs offline CPU OCR + SLANet table reconstruction.
3. **Optional Independent Audit (`Poppler pdftotext`)**: If `pdftotext` is installed on PATH, cross-checks word coverage locally.
4. **Optional Vision AI Fallback**: Uses either local **PaddleOCR-VL-1.8-GGUF** (auto-managed inside the app) or **Google Gemini Vision** only when needed or chosen.
5. **Smart Correction Memory**: Applies saved engineering text fixes, merged/centered headers (`ALLOWABLE LOADS`, `FORCES(KN)`, `MOMENTS(KNm)`), and learns safely from your inline cell edits.

---

## Extraction Modes (Pick on Upload Page)

| Mode | UI Option | How It Works | Internet Needed? |
| :--- | :--- | :--- | :--- |
| **Mode 2 (Default)** | `1) Smart Hybrid Auto (Local Fast + Gemini Token Saver)` | Uses local C# engines (`PdfPig` + `OpenCV` + `PaddleOCR`) first; calls Gemini only if a page fails local quality checks (when key configured). | Only for difficult fallback pages |
| **Mode 3** | `2) Gemini AI Only (Every Page)` | Sends every page to Google Gemini Vision AI. | Yes (requires API key) |
| **Mode 1** | `3) Fast Local Only (PdfPig + OpenCV + Poppler + PaddleOCR)` | 100% offline local extraction with zero cloud calls. | No |
| **Mode 4** | `4) PaddleOCR-VL-1.8 GGUF Only (Local VLM + Correction Memory)` | Runs the local Vision-Language model (`PaddleOCR-VL-1.8-GGUF`) across all pages/CAD panels + Correction Memory. | No (after 1-time model install) |

---

## Optional Add-Ons (Inside the App — Zero Complex Setup)

### A. Built-In Local VLM (`PaddleOCR-VL-1.8-GGUF`) — 1-Click Install
Because GGUF weights (~1.8 GB total) exceed GitHub's 100 MB file limit, model weights are **not** stored inside this Git repo.
To use **Mode 4**, simply:
1. Run the app and click **AI Engine** in the top navigation bar.
2. Click **Install & Auto-Start** — the app downloads the GGUF model, projector (`mmproj`), and `llama.cpp` Windows runtime into `PdfSolverMvc/Models/PaddleOCR-VL-1.8-GGUF/` and manages `llama-server` automatically inside the app lifecycle (lazy-started only when needed).

### B. Google Gemini Cloud AI (Optional)
Create **`PdfSolverMvc/appsettings.Development.json`** *(gitignored, so your keys stay private)*:
```json
{
  "Gemini": {
    "Enabled": true,
    "ApiKeys": [
      "YOUR_GEMINI_API_KEY"
    ],
    "Model": "gemini-3.8-flash",
    "FallbackModel": "gemini-3.5-flash",
    "FallbackModels": [ "gemini-3.5-flash", "gemini-3-flash-preview" ]
  }
}
```
*(You can also use environment variables `GEMINI_API_KEY` or `GEMINI_API_KEYS`.)*

### C. Poppler `pdftotext` (Optional)
- **Windows**: Install Poppler and add its `bin` folder to `PATH` (if skipped, the app still runs cleanly without Poppler).
- **macOS**: `brew install poppler`

---

## Features You Get on Every Extracted PDF

- **Interactive Grid View**: Edit any cell or click/add rules directly to **Correction Memory** (Find & Replace, Rename Header, Force Plain/Strike, Move Rows/Columns, Merge & Center Blocks).
- **Markdown View (`.md`)**: Inspect clean rendered Markdown tables directly in the Details view.
- **One-Click Exports**:
  - **CSV (`.csv`)** — normalized UTF-8 BOM columns
  - **Excel (`.xlsx`)** — real `.png` images anchored inside matching cells, `<strike/>` formatting, red/blue colors, and merged headers
  - **Aligned Plaintext (`.txt`)**
  - **Exclude Crossed-Out Option** (`excludeStruck=true`) on exports
  - **Page Classification JSON** saved in `Storage:JsonExportFolder` (`PdfPageJsonResponses/` by default)

---

## Folder Structure

```text
LT3/
├── PdfSolverMvc.sln                         # .NET 11 solution
├── README.md                                # This guide
├── .gitignore                               # Ignores build outputs, DB, uploads, secrets & GGUF >100 MB
├── PdfSolverMvc/                            # ASP.NET Core MVC Web Application
│   ├── Program.cs                           # Startup, DI, SQLite auto-migration & rule seeding
│   ├── appsettings.json                     # Clean safe defaults (ready to clone & run)
│   ├── Controllers/PdfController.cs         # Upload, Index, Details, Exports, Inline Edit & Rules
│   ├── Data/AppDbContext.cs                 # EF Core + SQLite context
│   ├── Models/                              # Document records, ExtractionMode, CorrectionRule
│   ├── Services/                            # PdfPig, OpenCV, Sdcb.PaddleOCR, PaddleVL, Gemini, Exports, CorrectionMemory
│   └── Views/                               # Bootstrap 5 UI (Upload, Index, Details + AI Engine Modal)
└── PdfSolverMvc.Tests/                      # 86 xUnit tests
```

---

## License / Tech Stack
- **.NET 11 / ASP.NET Core MVC / EF Core SQLite**
- **`UglyToad.PdfPig`** (`0.1.16`), **`PDFtoImage`** (`4.1.0`) / **SkiaSharp**
- **`Sdcb.OpenCvSharp4`** & **`Sdcb.PaddleOCR`** (`3.3.1`)
- **Built-in OpenXML** (`.xlsx` with embedded images, no paid Office libraries needed)
