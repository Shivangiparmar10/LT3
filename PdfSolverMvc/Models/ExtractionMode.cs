namespace PdfSolverMvc.Models;

public enum ExtractionMode
{
    NativeOnly = 1,   // Local deterministic extraction with PdfPig, OpenCV, Poppler, and PaddleOCR
    TokenSaver = 2,   // Local extraction first, with Gemini fallback on complex pages when configured
    FullAi = 3,       // Gemini on every page; error if no key is configured
    PaddleVlOnly = 4  // Local PaddleOCR-VL-1.8-GGUF VLM alone on every page (+ Correction Memory)
}
