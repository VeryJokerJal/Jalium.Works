using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

/// <summary>Projects editable runs and readable equations onto one text range for search.</summary>
internal sealed class SlideSearchRichText
{
    private sealed record Part(int Start, int End, SlideTextRun? Run, SlideRichParagraph? NextParagraph);
    private readonly SlideRichParagraph _first;
    private readonly Part[] _parts;

    internal SlideSearchRichText(SlideRichText rich)
    {
        _first = rich.Paragraphs[0];
        var parts = new List<Part>();
        var text = new StringBuilder();
        for (int index = 0; index < rich.Paragraphs.Length; index++)
        {
            var paragraph = rich.Paragraphs[index];
            if (index != 0)
            {
                parts.Add(new(text.Length, text.Length + 1, null, paragraph));
                text.Append('\n');
            }
            foreach (var run in paragraph.Runs)
            {
                ModelLength += run.Text.Length;
                string visible = run.Equation is { } equation ? LinearMath.Format(equation) : run.Text;
                if (visible.Length == 0)
                {
                    if (run.Equation is not null) visible = run.Text;
                    else continue;
                }
                int start = text.Length;
                text.Append(visible);
                parts.Add(new(start, text.Length, run, null));
            }
        }
        ModelLength += rich.Paragraphs.Length - 1;
        Text = text.ToString();
        _parts = parts.ToArray();
    }

    internal string Text { get; }
    internal int ModelLength { get; }

    internal bool ContainsEquation(int start, int length)
    {
        int end = start + length;
        for (int index = PartAt(start); index < _parts.Length && _parts[index].Start < end; index++)
            if (_parts[index].Run?.Equation is not null) return true;
        return false;
    }

    internal bool MatchesFormat(int start, int length, SlideSearchFormat filter, SlideRunStyle inherited)
    {
        int end = start + length;
        bool hasContent = false;
        for (int index = PartAt(start); index < _parts.Length && _parts[index].Start < end; index++)
        {
            if (_parts[index].Run is not { } run) continue;
            if (!filter.Matches(run.Style, inherited)) return false;
            hasContent = true;
        }
        return hasContent;
    }

    internal IEnumerable<(int Start, int Length)> FormatRanges(SlideSearchFormat filter, SlideRunStyle inherited)
    {
        int start = -1, end = -1;
        foreach (var part in _parts)
        {
            if (part.Run is { } run && filter.Matches(run.Style, inherited))
            {
                if (start < 0) start = part.Start;
                end = part.End;
            }
            else if (start >= 0)
            {
                yield return (start, end - start);
                start = -1;
            }
        }
        if (start >= 0) yield return (start, end - start);
    }

    private int PartAt(int offset)
    {
        int low = 0, high = _parts.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (_parts[middle].End <= offset) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    internal SlideRichText Replace(IReadOnlyList<SlideReplacement> changes)
    {
        var output = new ParagraphOutput(_first);
        int position = 0, index = 0;
        foreach (var change in changes)
        {
            Transfer(change.Match.Start, keep: true);
            var style = index < _parts.Length && _parts[index].Run is { } run ? run.Style : output.LastStyle;
            output.Insert(change.Replacement, style);
            Transfer(change.Match.Start + change.Match.Text.Length, keep: false);
        }
        Transfer(Text.Length, keep: true);
        return output.Finish();

        void Transfer(int end, bool keep)
        {
            while (position < end)
            {
                var part = _parts[index];
                int next = Math.Min(end, part.End);
                if (keep)
                {
                    if (part.NextParagraph is { } paragraph) output.Break(paragraph);
                    else if (part.Run is { Equation: not null } equation) output.Equation(equation);
                    else if (part.Run is { } text) output.Append(text.Text.AsSpan(position - part.Start, next - position), text.Style);
                }
                position = next;
                if (position == part.End) index++;
            }
        }
    }

    private sealed class ParagraphOutput(SlideRichParagraph initial)
    {
        private readonly List<SlideRichParagraph> _paragraphs = [];
        private readonly List<SlideTextRun> _runs = [];
        private readonly StringBuilder _text = new();
        private SlideRichParagraph _format = initial;
        private SlideRunStyle? _style;

        internal SlideRunStyle? LastStyle => _text.Length != 0 ? _style : _runs.LastOrDefault()?.Style;

        internal void Append(ReadOnlySpan<char> value, SlideRunStyle? style)
        {
            if (value.IsEmpty) return;
            if (_style != style) Flush();
            _style = style;
            _text.Append(value);
        }

        internal void Equation(SlideTextRun run)
        {
            Flush();
            _runs.Add(run);
        }

        internal void Insert(string replacement, SlideRunStyle? style)
        {
            var lines = replacement.AsSpan();
            int index;
            while ((index = lines.IndexOf('\n')) >= 0)
            {
                Append(lines[..index], style);
                Break(_format);
                lines = lines[(index + 1)..];
            }
            Append(lines, style);
        }

        internal void Break(SlideRichParagraph next)
        {
            if (_paragraphs.Count == SlideRichText.MaximumParagraphs)
                throw new InvalidDataException("替换后的段落数量超出支持范围。");
            Flush();
            _paragraphs.Add(_format with { Runs = _runs.Count == 0 ? [new SlideTextRun("")] : [.. _runs] });
            _runs.Clear();
            _format = next;
        }

        internal SlideRichText Finish()
        {
            Break(_format);
            return new([.. _paragraphs]);
        }

        private void Flush()
        {
            if (_text.Length == 0) return;
            _runs.Add(new(_text.ToString(), _style));
            _text.Clear();
        }
    }
}
