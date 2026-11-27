using System.Collections.Immutable;
using System.Xml;

namespace Jalium.Works.Engine;

public enum TextNoteKind { Footnote, Endnote }
public enum TextNoteRestart { Continuous, EachSection }

public sealed record TextNoteNumbering(TextNoteRestart Restart = TextNoteRestart.Continuous,
    TextListFormat Format = TextListFormat.Decimal, int Start = 1);

public sealed record TextNoteSettings(TextNoteNumbering? FootnoteNumbering = null, TextNoteNumbering? EndnoteNumbering = null,
    bool ShowFootnoteSeparator = true);

/// <summary>A note anchored at a UTF-16 insertion point in a body or table paragraph.</summary>
public sealed record TextNote(Guid Id, TextNoteKind Kind, Guid ParagraphId, int Offset, string Body);

public sealed record TextNoteEntry(TextNote Note, string Label, int SectionNumber);

public sealed record SetTextNote(TextNote Note) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [Note.Id, Note.ParagraphId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持脚注或尾注。");
        int index = DocumentValidation.FindIndex(text.Notes, note => note.Id == Note.Id);
        if (index >= 0 && text.Notes[index] == Note) return text;
        var updated = text with { Notes = index >= 0 ? text.Notes.SetItem(index, Note) : text.Notes.Add(Note) };
        TextNotes.Validate(updated);
        return updated;
    }
}

public sealed record DeleteTextNote(Guid NoteId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [NoteId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持脚注或尾注。");
        int index = DocumentValidation.IndexOf(text.Notes, note => note.Id == NoteId);
        return text with { Notes = text.Notes.RemoveAt(index) };
    }
}

public sealed record SetTextNoteSettings(TextNoteSettings? Settings) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("当前文档不支持脚注或尾注。");
        if (Settings == text.NoteSettings) return text;
        var updated = text with { NoteSettings = Settings };
        TextNotes.Validate(updated);
        return updated;
    }
}

public static class TextNotes
{
    internal const int MaximumNotes = 4096, MaximumBody = 32_768;
    private const int MaximumTotalCharacters = 2_000_000;

    public static ImmutableArray<TextNoteEntry> Resolve(TextDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Notes.IsEmpty) return [];
        var byParagraph = document.Notes.ToLookup(note => note.ParagraphId);
        var tables = document.Tables.ToLookup(table => table.AfterParagraphId);
        var foot = document.NoteSettings?.FootnoteNumbering ?? new();
        var end = document.NoteSettings?.EndnoteNumbering ?? new();
        var result = ImmutableArray.CreateBuilder<TextNoteEntry>(document.Notes.Length);
        int section = 0, footNumber = foot.Start, endNumber = end.Start;
        AddTables(null);
        foreach (var paragraph in document.Paragraphs)
        {
            AddParagraph(paragraph);
            if (section < document.SectionBreaks.Length && document.SectionBreaks[section].AfterParagraphId == paragraph.Id)
            {
                section++;
                if (foot.Restart == TextNoteRestart.EachSection) footNumber = foot.Start;
                if (end.Restart == TextNoteRestart.EachSection) endNumber = end.Start;
            }
            AddTables(paragraph.Id);
        }
        return result.MoveToImmutable();

        void AddTables(Guid? after)
        {
            foreach (var table in tables[after])
                foreach (var paragraph in table.Rows.SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs))
                    AddParagraph(paragraph);
        }

        void AddParagraph(TextParagraph paragraph)
        {
            foreach (var note in byParagraph[paragraph.Id].OrderBy(note => note.Offset))
            {
                string label = note.Kind == TextNoteKind.Footnote ? TextNumbering.Format(footNumber++, foot.Format) : TextNumbering.Format(endNumber++, end.Format);
                result.Add(new(note, label, section + 1));
            }
        }
    }

    internal static TextDocument Remap(TextDocument previous, TextDocument replacement,
        (Guid Paragraph, int Start, int OldEnd, int NewEnd)? exact = null)
    {
        if (previous.Notes.IsEmpty) return replacement;
        var old = TextComments.Paragraphs(previous).ToDictionary(paragraph => paragraph.Id);
        var current = TextComments.Paragraphs(replacement).ToDictionary(paragraph => paragraph.Id);
        var edits = new Dictionary<Guid, (int Start, int OldEnd, int NewEnd, int Earliest)>();
        var output = ImmutableArray.CreateBuilder<TextNote>();
        bool changed = false;
        foreach (var note in previous.Notes)
        {
            if (!current.TryGetValue(note.ParagraphId, out var target)) { changed = true; continue; }
            var source = old[note.ParagraphId];
            if (source.Runs == target.Runs) { output.Add(note); continue; }
            if (!edits.TryGetValue(note.ParagraphId, out var change))
            {
                string before = source.Text, after = target.Text;
                if (before == after) change = (before.Length, before.Length, before.Length, before.Length);
                else if (exact is { } precise && precise.Paragraph == note.ParagraphId)
                    change = (precise.Start, precise.OldEnd, precise.NewEnd, precise.Start);
                else
                {
                    var range = TextNavigation.ChangedRange(before, after);
                    change = (range.Start, range.OldEnd, range.NewEnd, TextComments.EarliestEquivalentEdit(before, after, range.Start, range.OldEnd, range.NewEnd));
                }
                edits.Add(note.ParagraphId, change);
            }
            var (start, oldEnd, newEnd, earliest) = change;
            bool removedAtAnyPlacement = note.Offset >= start && note.Offset < earliest + oldEnd - start;
            if (earliest < start && note.Offset >= earliest && note.Offset < oldEnd && !removedAtAnyPlacement)
                throw new InvalidOperationException("重复文字中的注释位置不明确，请先单独删除注释或在其他位置编辑。");
            if (note.Offset >= start && note.Offset < oldEnd) { changed = true; continue; }
            int offset = note.Offset >= oldEnd ? note.Offset + newEnd - oldEnd : note.Offset;
            output.Add(offset == note.Offset ? note : note with { Offset = offset });
            changed |= offset != note.Offset;
        }
        var result = changed ? replacement with { Notes = output.ToImmutable() } : replacement;
        Validate(result);
        return result;
    }

    internal static void Validate(TextDocument document)
    {
        Check(document.NoteSettings?.FootnoteNumbering);
        Check(document.NoteSettings?.EndnoteNumbering);
        if (document.Notes.IsDefault || document.Notes.Length > MaximumNotes) Fail();
        if (document.Notes.IsEmpty) return;
        var paragraphs = TextComments.Paragraphs(document).ToDictionary(paragraph => paragraph.Id);
        var ids = new HashSet<Guid>();
        long total = 0;
        foreach (var note in document.Notes)
        {
            if (note is null || note.Id == Guid.Empty || !ids.Add(note.Id) || !Enum.IsDefined(note.Kind) ||
                !paragraphs.TryGetValue(note.ParagraphId, out var paragraph) || !TextComments.ValidRange(paragraph.Text, note.Offset, 0) ||
                note.Body is null || note.Body.Length > MaximumBody || (total += note.Body.Length) > MaximumTotalCharacters ||
                !SafeBody(note.Body)) Fail();
        }

        static void Check(TextNoteNumbering? numbering)
        {
            if (numbering is not null && (numbering.Start is < 1 or > 32_767 || !Enum.IsDefined(numbering.Restart) || !SupportedFormat(numbering.Format))) Fail();
        }
    }

    internal static bool SupportedFormat(TextListFormat format) => format is TextListFormat.Decimal or TextListFormat.DecimalZero or
        TextListFormat.UpperLetter or TextListFormat.LowerLetter or TextListFormat.UpperRoman or TextListFormat.LowerRoman;

    internal static bool SafeBody(string text)
    {
        try { XmlConvert.VerifyXmlChars(text); return true; }
        catch (XmlException) { return false; }
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Fail() => throw new InvalidDataException("脚注或尾注的位置、内容或编号超出支持范围。");
}
