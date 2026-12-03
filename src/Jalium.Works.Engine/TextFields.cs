using System.Collections.Immutable;
using System.Text;
using System.Xml;

namespace Jalium.Works.Engine;

/// <summary>Word field instruction, with nested field substitutions at UTF-16 offsets in the code.</summary>
public sealed record TextFieldDefinition(string Code, bool Locked = false, bool Dirty = false, bool HasResult = true)
{
    public ImmutableArray<TextFieldArgument> Arguments { get; init; } = [];
}

/// <summary>A field embedded in another field's instruction. Its result is separate from visible paragraph text.</summary>
public sealed record TextFieldArgument(int CodeOffset, TextField Field, string CachedResult);

/// <summary>A Word field whose cached result occupies a range in its enclosing text. Result fields use the same coordinates.</summary>
public sealed record TextField(Guid Id, int Start, int Length, TextFieldDefinition Definition)
{
    public ImmutableArray<TextField> ResultFields { get; init; } = [];
}

internal static class TextFields
{
    internal const int MaximumPerParagraph = 1024, MaximumDepth = 10, MaximumCodeLength = 8_192;

    internal static bool SafeInstruction(string code, string? operation = null)
    {
        if (code.Length > MaximumCodeLength) return false;
        operation ??= InstructionTokens(code).FirstOrDefault()?.ToUpperInvariant();
        if (operation is not ("PAGE" or "NUMPAGES" or "REF" or "PAGEREF" or "SEQ"))
            return false;
        try { XmlConvert.VerifyXmlChars(code); }
        catch (XmlException) { return false; }
        return true;
    }

    internal static List<string> InstructionTokens(string code)
    {
        var tokens = new List<string>();
        for (int index = 0; index < code.Length;)
        {
            while (index < code.Length && char.IsWhiteSpace(code[index])) index++;
            if (index == code.Length) break;
            bool quoted = code[index] == '"';
            if (quoted) index++;
            var value = new StringBuilder();
            while (index < code.Length)
            {
                char current = code[index];
                if (quoted && current == '"' || !quoted && char.IsWhiteSpace(current)) break;
                if (quoted && current == '\\' && index + 1 < code.Length && code[index + 1] is '"' or '\\')
                    current = code[++index];
                value.Append(current);
                index++;
            }
            if (quoted && index < code.Length) index++;
            tokens.Add(value.ToString());
        }
        return tokens;
    }

    internal static ParagraphLink? ImportHyperlink(List<string> tokens, Guid id, int start, int length)
    {
        string? address = null, tip = null, anchor = null;
        for (int i = 1; i < tokens.Count; i++)
        {
            if (tokens[i].Equals("\\l", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count) anchor = tokens[++i];
            else if (tokens[i].Equals("\\o", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count) tip = tokens[++i];
            else if (tokens[i].Equals("\\t", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count) i++;
            else if (tokens[i].Length > 0 && !tokens[i].StartsWith('\\')) address ??= tokens[i];
        }
        var kind = address is null ? TextLinkKind.Bookmark : TextLinkKind.External;
        string? destination = address ?? anchor;
        string? targetAnchor = address is null ? null : anchor;
        return destination is not null && length > 0 && TextNavigation.ValidTarget(kind, destination, targetAnchor, tip)
            ? new(id, start, length, kind, destination, tip, targetAnchor) : null;
    }

    internal static void Validate(TextParagraph paragraph, HashSet<Guid> ids)
    {
        if (paragraph.Fields.IsDefault) Fail();
        if (paragraph.Fields.IsEmpty) return;
        int count = 0;
        string text = paragraph.Text;
        Level(paragraph.Fields, text, 0, text.Length, 0);

        void Level(ImmutableArray<TextField> fields, string source, int from, int to, int depth)
        {
            if (fields.IsDefault || depth > MaximumDepth) Fail();
            int previous = from;
            foreach (var field in fields)
            {
                if (field is null || field.Definition is null || field.ResultFields.IsDefault || field.Id == Guid.Empty || !ids.Add(field.Id) ||
                    ++count > MaximumPerParagraph || field.Start < previous || field.Length < 0 || field.Start > to - field.Length ||
                    !TextNavigation.Boundary(source, field.Start) || !TextNavigation.Boundary(source, field.Start + field.Length))
                    Fail();
                previous = field.Start + field.Length;
                var definition = field.Definition;
                if (definition.Code is null || definition.Code.Length > MaximumCodeLength || definition.Arguments.IsDefault ||
                    !definition.HasResult && (field.Length != 0 || !field.ResultFields.IsEmpty)) Fail();
                ValidateXml(definition.Code);
                int lastArgument = 0;
                foreach (var argument in definition.Arguments)
                {
                    if (argument is null || argument.Field is null || argument.CachedResult is null ||
                        argument.CachedResult.Length > MaximumCodeLength || argument.CodeOffset < lastArgument ||
                        argument.CodeOffset > definition.Code.Length || !TextNavigation.Boundary(definition.Code, argument.CodeOffset) ||
                        argument.Field.Start != 0 || argument.Field.Length != argument.CachedResult.Length) Fail();
                    lastArgument = argument.CodeOffset;
                    ValidateXml(argument.CachedResult);
                    Level([argument.Field], argument.CachedResult, 0, argument.CachedResult.Length, depth + 1);
                }
                if (!field.ResultFields.IsEmpty) Level(field.ResultFields, source, field.Start, previous, depth + 1);
            }
        }

        static void ValidateXml(string value)
        {
            try { XmlConvert.VerifyXmlChars(value); }
            catch (XmlException) { Fail(); }
        }
    }

    internal static IEnumerable<TextField> Visible(ImmutableArray<TextField> fields)
    {
        foreach (var field in fields)
        {
            yield return field;
            foreach (var nested in Visible(field.ResultFields)) yield return nested;
        }
    }

    internal static ImmutableArray<TextField> Remap(ImmutableArray<TextField> fields, int start, int oldEnd, int newEnd)
    {
        if (fields.IsEmpty || start == oldEnd && start == newEnd) return fields;
        return [.. fields.Where(field => oldEnd <= field.Start || start >= field.Start + field.Length)
            .Select(field => oldEnd <= field.Start ? Shift(field, newEnd - oldEnd) : field)];
    }

    internal static TextField Shift(TextField field, int delta) => delta == 0 ? field : field with
    {
        Start = field.Start + delta,
        ResultFields = [.. field.ResultFields.Select(child => Shift(child, delta))]
    };

    internal static bool OverlapsInlineObject(TextParagraph paragraph, TextField field)
    {
        int offset = 0, end = field.Start + field.Length;
        foreach (var run in paragraph.Runs)
        {
            int next = offset + run.Text.Length;
            if (offset >= end) break;
            if (run.Picture is not null && offset >= field.Start ||
                (run.Equation is not null || run.ContentControl is not null) && next > field.Start) return true;
            offset = next;
        }
        return false;
    }

    internal static TextParagraph ReplaceResult(TextParagraph paragraph, TextField field, string result, bool textChanged)
    {
        var body = textChanged ? TextNavigation.ReplaceRunsAt(paragraph, ReplaceRuns(paragraph, field.Start, field.Start + field.Length, result),
            field.Start, field.Start + field.Length, result.Length) : paragraph;
        var replacement = field with
        {
            Length = result.Length, Definition = field.Definition with { Dirty = false, HasResult = true }, ResultFields = []
        };
        int index = paragraph.Fields.IndexOf(field);
        int delta = result.Length - field.Length;
        return body with
        {
            Fields = [.. paragraph.Fields.Take(index), replacement, .. paragraph.Fields.Skip(index + 1).Select(item => Shift(item, delta))]
        };
    }

    internal static TextParagraph ApplyCache(TextParagraph paragraph, TextField field, string result, ImmutableArray<ParagraphLink> links,
        bool replaceLinks = false, bool referenceLink = false)
    {
        int start = field.Start, end = start + field.Length;
        var keepLinks = replaceLinks
            ? paragraph.Links.Where(link => link.Start < start || link.Start + link.Length > end).ToImmutableArray()
            : referenceLink ? paragraph.Links.RemoveAll(link => link.Id == TextReferenceFields.LinkId(field.Id)) : paragraph.Links;
        if (keepLinks.Length + links.Length > TextNavigation.MaximumPerParagraph) links = [];
        var valueLinks = links.Select(link => link with { Start = start + link.Start }).ToImmutableArray();
        bool unchangedText = paragraph.Text.AsSpan(start, field.Length).SequenceEqual(result);
        if (unchangedText && field.Definition.HasResult && !field.Definition.Dirty && field.ResultFields.IsEmpty &&
            paragraph.Links.SequenceEqual(keepLinks.Concat(valueLinks).OrderBy(link => link.Start))) return paragraph;

        var body = ReplaceResult(paragraph with { Links = keepLinks }, field, result, !unchangedText);
        return body with { Links = [.. body.Links.Concat(valueLinks).OrderBy(link => link.Start)] };
    }

    internal static ImmutableArray<TextRun> ReplaceRuns(TextParagraph paragraph, int start, int end, string value)
    {
        var runs = ImmutableArray.CreateBuilder<TextRun>();
        int offset = 0;
        bool inserted = false;
        TextFormat? lastFormat = null;
        foreach (var run in paragraph.Runs)
        {
            if (run.Picture is not null) { runs.Add(run); continue; }
            int next = offset + run.Text.Length;
            if (offset < start) runs.Add(run with { Text = run.Text[..Math.Min(start - offset, run.Text.Length)] });
            if (!inserted && (start < next || start == offset))
            {
                if (value.Length > 0) runs.Add(new(value, run.Format));
                inserted = true;
            }
            if (next > end) runs.Add(run with { Text = run.Text[Math.Max(0, end - offset)..] });
            offset = next;
            lastFormat = run.Format;
        }
        if (!inserted && value.Length > 0) runs.Add(new(value, lastFormat ?? new TextFormat()));
        if (runs.Count == 0) runs.Add(new(""));
        return runs.ToImmutable();
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Fail() => throw new InvalidDataException("文字域范围、嵌套结构或代码无效。");
}
