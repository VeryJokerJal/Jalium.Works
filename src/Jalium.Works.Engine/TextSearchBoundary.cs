using System.Globalization;
using System.Text;

namespace Jalium.Works.Engine;

/// <summary>The same Unicode word boundaries for document, worksheet and slide searches.</summary>
internal static class TextSearchBoundary
{
    internal static bool IsWholeWord(string text, int start, int length) =>
        !WordBefore(text, start) && !WordAfter(text, start + length);

    internal static bool InsideWord(string text, int position) => WordBefore(text, position) && WordAfter(text, position);

    private static bool WordBefore(string text, int position) => position > 0 &&
        Rune.DecodeLastFromUtf16(text.AsSpan(0, position), out var before, out _) == System.Buffers.OperationStatus.Done && IsWord(before);

    private static bool WordAfter(string text, int position) => position < text.Length &&
        Rune.DecodeFromUtf16(text.AsSpan(position), out var after, out _) == System.Buffers.OperationStatus.Done && IsWord(after);

    private static bool IsWord(Rune value) => value.Value == '_' || Rune.IsLetterOrDigit(value) || Rune.GetUnicodeCategory(value) is
        UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark or
        UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;
}
