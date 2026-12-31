

namespace MonoFlow.Infrastructure;

public sealed record DocumentVisualImage(
    string UnitKey,
    int UnitNumber,
    int ImageNumber,
    string SourceKind,
    string ContentType,
    byte[] Bytes);

public enum LocalPageOcrStatus { Succeeded, Unavailable, Failed }

public sealed record LocalOcrBox(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
}

public sealed record LocalOcrLine(string Text, double Confidence, LocalOcrBox Box);

public sealed record LocalPageOcrResult(
    LocalPageOcrStatus Status,
    string Text,
    IReadOnlyList<LocalOcrLine> Lines,
    string Model,
    int PageWidth,
    int PageHeight,
    string? Error = null)
{
    public double AverageConfidence => Lines.Count == 0 ? 0 : Lines.Average(line => line.Confidence);
    public double MinimumConfidence => Lines.Count == 0 ? 0 : Lines.Min(line => line.Confidence);
}

public sealed record LocalOcrQualityDecision(bool Accepted, string Reason);

public interface ILocalPageOcrService
{
    Task<LocalPageOcrResult> RecognizeAsync(DocumentVisualImage image, CancellationToken cancellationToken = default);
}

public sealed class LocalOcrQualityGate
{
    private const int MaximumLocalLines = 120;

    public LocalOcrQualityDecision Evaluate(LocalPageOcrResult result, DocumentProcessingSettings options)
    {
        if (result.Status != LocalPageOcrStatus.Succeeded)
            return new(false, result.Error ?? "本地 OCR 不可用");
        var characterCount = result.Text.Count(character => !char.IsWhiteSpace(character));
        if (characterCount < options.LocalOcrMinimumCharacters)
            return new(false, $"本地 OCR 仅识别到 {characterCount} 个有效字符");
        if (result.AverageConfidence < options.LocalOcrAverageConfidence)
            return new(false, $"本地 OCR 平均置信度 {result.AverageConfidence:F2} 低于 {options.LocalOcrAverageConfidence:F2}");
        if (result.MinimumConfidence < options.LocalOcrMinimumLineConfidence)
            return new(false, $"本地 OCR 最低行置信度 {result.MinimumConfidence:F2} 低于 {options.LocalOcrMinimumLineConfidence:F2}");
        if (result.Lines.Count > MaximumLocalLines)
            return new(false, $"页面包含 {result.Lines.Count} 个文本区域，版式过于密集");
        if (HasAmbiguousColumns(result))
            return new(false, "页面疑似包含多栏或表格，需视觉模型保留阅读结构");
        if (HasFormulaLikeContent(result.Text))
            return new(false, "页面包含较多公式符号，需视觉模型复核");
        return new(true, "本地 OCR 质量通过");
    }

    private static bool HasAmbiguousColumns(LocalPageOcrResult result)
    {
        if (result.Lines.Count < 8 || result.PageWidth <= 0) return false;
        var ambiguousRows = 0;
        for (var index = 0; index < result.Lines.Count; index++)
        {
            var current = result.Lines[index].Box;
            for (var otherIndex = index + 1; otherIndex < result.Lines.Count; otherIndex++)
            {
                var other = result.Lines[otherIndex].Box;
                var overlap = Math.Min(current.Bottom, other.Bottom) - Math.Max(current.Top, other.Top);
                if (overlap <= Math.Min(current.Height, other.Height) * .55) continue;
                var gap = Math.Max(current.Left, other.Left) - Math.Min(current.Right, other.Right);
                if (gap > result.PageWidth * .04) { ambiguousRows++; break; }
            }
        }
        return ambiguousRows >= 4;
    }

    private static bool HasFormulaLikeContent(string text)
    {
        const string symbols = "∑∏∫√∞≈≠≤≥∂∇⊥∥";
        var count = text.Count(symbols.Contains) + text.Count(character => character is '=' or '±' or '×' or '÷');
        return count >= 4;
    }
}

public sealed record DocumentProcessingSettings(int LocalOcrMinimumCharacters=10,double LocalOcrAverageConfidence=.90,double LocalOcrMinimumLineConfidence=.70);
