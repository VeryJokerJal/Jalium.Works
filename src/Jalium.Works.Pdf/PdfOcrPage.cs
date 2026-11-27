using System.Collections.Immutable;
using System.Text;

namespace Jalium.Works.Pdf;

public enum PdfOcrRotation { None, Clockwise90, Clockwise180, Clockwise270 }

public sealed record PdfOcrLanguage(string LanguageTag, string DisplayName);

/// <summary>A recognized word with its bounds on the original, visible PDF page.</summary>
public sealed record PdfOcrWord(string Text, PdfAnnotationBox Bounds);

/// <summary>A source line and optional correction. Bounds are fractions of the visible page from its top-left.</summary>
public sealed record PdfOcrLine(string RecognizedText, PdfAnnotationBox Bounds, ImmutableArray<PdfOcrWord> Words,
    string? Correction = null)
{
    public string Text => Correction ?? RecognizedText;
}

/// <summary>Recognition of one page. Corrections remain separate from the page image and PDF bytes.</summary>
public sealed record PdfOcrPage(int PageNumber, string LanguageTag, PdfOcrRotation InputRotation,
    double? DetectedTextAngle, ImmutableArray<PdfOcrLine> Lines)
{
    /// <summary>The SHA-256 of the original PDF bytes. A searchable copy requires this source identity.</summary>
    public string? SourceSha256 { get; init; }

    /// <summary>Returns a copy with a correction to the zero-based line. Null restores the recognized text.</summary>
    public PdfOcrPage CorrectLine(int index, string? correction)
    {
        if ((uint)index >= (uint)Lines.Length) throw new ArgumentOutOfRangeException(nameof(index));
        if (correction is { Length: > 4096 } || correction.AsSpan().IndexOfAny('\r', '\n', '\u2028') >= 0 ||
            correction?.Contains('\u2029') == true)
            throw new ArgumentException("校正内容必须在一行以内，最多 4096 个字符。", nameof(correction));
        return this with { Lines = Lines.SetItem(index, Lines[index] with { Correction = correction }) };
    }

    /// <summary>Returns zero-based line indexes using the effective text, including corrections.</summary>
    public ImmutableArray<int> FindLines(string query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        string compactQuery = RemoveHanSpacing(query);
        var indexes = ImmutableArray.CreateBuilder<int>();
        for (int index = 0; index < Lines.Length; index++)
        {
            string text = Lines[index].Text;
            if (text.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                RemoveHanSpacing(text).Contains(compactQuery, StringComparison.OrdinalIgnoreCase))
                indexes.Add(index);
        }
        return indexes.ToImmutable();
    }

    internal static string RemoveHanSpacing(string text)
    {
        StringBuilder? result = null;
        int firstUnwritten = 0;
        for (int index = 1; index < text.Length - 1; index++)
        {
            if (!char.IsWhiteSpace(text[index])) continue;
            int start = index;
            while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
            int previous = start - 1;
            if (previous > 0 && char.IsLowSurrogate(text[previous])) previous--;
            if (!IsHanAt(text, previous) || !IsHanAt(text, index)) continue;
            (result ??= new StringBuilder(text.Length)).Append(text, firstUnwritten, start - firstUnwritten);
            firstUnwritten = index;
        }
        return result is null ? text : result.Append(text, firstUnwritten, text.Length - firstUnwritten).ToString();
    }

    private static bool IsHanAt(string text, int index) => index < text.Length && Rune.TryGetRuneAt(text, index, out var rune) &&
        rune.Value is >= 0x3400 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x323AF;

    internal static PdfAnnotationBox MapToSource(PdfAnnotationBox rotated, PdfOcrRotation rotation) => rotation switch
    {
        PdfOcrRotation.None => rotated,
        PdfOcrRotation.Clockwise90 => new(rotated.Top, 1 - rotated.Right, rotated.Bottom, 1 - rotated.Left),
        PdfOcrRotation.Clockwise180 => new(1 - rotated.Right, 1 - rotated.Bottom, 1 - rotated.Left, 1 - rotated.Top),
        PdfOcrRotation.Clockwise270 => new(1 - rotated.Bottom, rotated.Left, 1 - rotated.Top, rotated.Right),
        _ => throw new ArgumentOutOfRangeException(nameof(rotation))
    };
}
