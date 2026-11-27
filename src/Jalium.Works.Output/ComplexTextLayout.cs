using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Jalium.Works.Engine;
using SkiaSharp;
using Hb = HarfBuzzSharp;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private static readonly Lazy<bool> CanShape = new(() =>
        {
            if (!UnicodeBidi.IsAvailable) return false;
            try { using var buffer = new Hb.Buffer(); return true; }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or TypeInitializationException)
            {
                return false;
            }
        });

        private readonly Dictionary<SKTypeface, ShapingFont?> _shapingFonts = [];

        private static bool UsesComplexLayout(IReadOnlyList<TextPiece> pieces) => pieces.Any(piece =>
            piece.Text.EnumerateRunes().Any(rune => rune.Value is >= 0x0590 and <= 0x109F or >= 0x1780 and <= 0x18AF or
                >= 0x200E and <= 0x200F or >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069 or
                >= 0xFB1D and <= 0xFDFF or >= 0xFE70 and <= 0xFEFC or 0x061C)) && CanShape.Value;

        private IEnumerable<TextLine> ComplexLines(IReadOnlyList<TextPiece> pieces, float width, float defaultPoints,
            float pictureHeight, Func<float>? lineWidth, bool measureFloating, bool chineseLayout = false,
            TextTypography? typography = null, TextPunctuationCompression? compression = null, TextDocumentGrid? characterGrid = null)
        {
            foreach (var paragraph in ComplexParagraphs(pieces))
            {
                using var bidi = UnicodeBidi.Open(paragraph.Text);
                var clusters = ShapeClusters(paragraph, bidi?.Levels);
                if (clusters.Count == 0)
                {
                    if (lineWidth is not null) width = lineWidth();
                    yield return BuildLine([], defaultPoints, true) with { SourceEnd = paragraph.HardBreakEnd };
                    continue;
                }

                if (characterGrid is { Mode: not TextDocumentGridMode.Lines })
                    for (int index = 0; index < clusters.Count; index++)
                        clusters[index] = clusters[index] with { Span = ApplyCharacterGrid(clusters[index].Span, characterGrid) };
                var spacing = chineseLayout ? ClusterSpacing(clusters, typography, compression, characterGrid) : null;
                for (int start = 0; start < clusters.Count;)
                {
                    token.ThrowIfCancellationRequested();
                    if (lineWidth is not null) width = lineWidth();
                    float advance = 0;
                    int end = start, fitting = start, preferred = start;
                    while (end < clusters.Count)
                    {
                        var cluster = clusters[end];
                        if (cluster.Span.Picture is { } picture)
                        {
                            var frame = measureFloating && picture.Model.Anchor is not null ? default : picture.Model.Layout(width, pictureHeight);
                            clusters[end] = cluster = cluster with
                            {
                                Span = cluster.Span with { Picture = picture with { Frame = frame }, Width = (float)frame.Width }
                            };
                        }
                        else if (cluster.Span.Equation is { } equation)
                        {
                            var fitted = equation.Fit(width, pictureHeight);
                            clusters[end] = cluster = cluster with { Span = cluster.Span with { Equation = fitted, Width = fitted.Width } };
                        }
                        advance += cluster.Span.Advance(0) + (end > start && spacing is not null ? spacing[end].GapBefore : 0);
                        if (end > start && advance > width) break;
                        end++;
                        if (end == clusters.Count) break;
                        if (spacing is not null && !CanBreakWordBoundary(spacing[end - 1], spacing[end], typography?.UseKinsoku != false))
                            continue;
                        fitting = end;
                        if (spacing is not null ? IsPreferredWordBoundary(spacing[end - 1], spacing[end]) : CanBreakAfter(cluster, clusters[end]))
                            preferred = end;
                    }
                    if (end < clusters.Count)
                        end = preferred > start ? preferred : fitting > start ? fitting : Math.Max(start + 1, end);
                    int visibleEnd = end;
                    if (end < clusters.Count && chineseLayout)
                        while (visibleEnd > start + 1 && clusters[visibleEnd - 1].Span.Text == " ") visibleEnd--;
                    int sourceEnd = clusters[end - 1].Span.SourceEnd;
                    if (end == clusters.Count) sourceEnd = Math.Max(sourceEnd, paragraph.HardBreakEnd);
                    yield return BuildComplexLine(clusters, spacing, bidi, start, visibleEnd, defaultPoints, end == clusters.Count)
                        with { SourceEnd = sourceEnd };
                    start = end;
                }
            }
        }

        private IEnumerable<ComplexParagraph> ComplexParagraphs(IReadOnlyList<TextPiece> pieces)
        {
            var inputs = new List<ComplexInput>();
            var text = new StringBuilder();
            int seen = 0;
            foreach (var piece in pieces)
            {
                if (piece.Equation is not null || piece.ContentControl is { Picture: null })
                {
                    var equation = EquationLayout(piece);
                    inputs.Add(new(text.Length, 1, new GlyphPiece("", equation.Width, null, piece.Color, false,
                        SourceEnd: piece.SourceStart < 0 ? -1 : piece.SourceStart + 1, Equation: equation), 0));
                    text.Append(TextEquation.Anchor);
                    continue;
                }
                if (piece.Picture is { } picture)
                {
                    inputs.Add(new(text.Length, 1, new GlyphPiece("", 0, null, SKColors.Transparent, false, picture,
                        SourceEnd: piece.ContentControl is not null && piece.SourceStart >= 0 ? piece.SourceStart + 1 : piece.SourceStart), 0));
                    text.Append('\uFFFC');
                    continue;
                }
                foreach (var (value, sourceEnd) in SourceElements(piece))
                {
                    if ((++seen & 4095) == 0) token.ThrowIfCancellationRequested();
                    var element = value;
                    if (element == "\n")
                    {
                        yield return new(text.ToString(), inputs, sourceEnd);
                        inputs = [];
                        text.Clear();
                        continue;
                    }
                    if (element == "\t") element = "    ";
                    var font = Font(piece, element);
                    inputs.Add(new(text.Length, element.Length, new GlyphPiece(element, 0, font, piece.Color, piece.Underline,
                        SourceEnd: sourceEnd, NoteId: piece.NoteId, SnapToGrid: piece.SnapToGrid), ScriptGroup(element)));
                    text.Append(element);
                }
            }
            yield return new(text.ToString(), inputs, -1);
        }

        private List<ComplexCluster> ShapeClusters(ComplexParagraph paragraph, byte[]? levels)
        {
            var result = new List<ComplexCluster>(paragraph.Inputs.Count);
            var parts = paragraph.Inputs;
            for (int start = 0; start < parts.Count;)
            {
                if ((start & 4095) == 0) token.ThrowIfCancellationRequested();
                var source = parts[start];
                if (source.Span.NoteId.HasValue || source.Span.Font is not { } font || ShapeFont(font.Typeface) is not { } shaper)
                {
                    result.Add(new(source.Start, source.Length, source.Span with { Width = fontWidth(source.Span) }, null));
                    start++;
                    continue;
                }
                int finish = start + 1, script = source.Script;
                byte level = levels?[source.Start] ?? 0;
                while (finish < parts.Count)
                {
                    var next = parts[finish];
                    if (next.Span.NoteId.HasValue || next.Span.Font != font || next.Span.Color != source.Span.Color || next.Span.Underline != source.Span.Underline ||
                        next.Span.SnapToGrid != source.Span.SnapToGrid ||
                        (levels?[next.Start] ?? 0) != level || script != 0 && next.Script != 0 && next.Script != script)
                        break;
                    if (script == 0) script = next.Script;
                    finish++;
                }
                int endOffset = parts[finish - 1].Start + parts[finish - 1].Length;
                using var buffer = new Hb.Buffer();
                buffer.AddUtf16(paragraph.Text, source.Start, endOffset - source.Start);
                buffer.Direction = (level & 1) != 0 ? Hb.Direction.RightToLeft : Hb.Direction.LeftToRight;
                buffer.GuessSegmentProperties();
                shaper.Font.Shape(buffer);
                AppendGlyphClusters(paragraph.Text, parts, start, finish, endOffset, buffer, font.Size / shaper.UnitsPerEm, result);
                start = finish;
            }
            return result;

            static float fontWidth(GlyphPiece span) => span.Font?.MeasureText(span.Text) ?? 0;
        }

        private static void AppendGlyphClusters(string text, List<ComplexInput> parts, int firstPart, int endPart, int end, Hb.Buffer buffer, float scale,
            List<ComplexCluster> result)
        {
            var source = parts[firstPart];
            var infos = buffer.GlyphInfos;
            var positions = buffer.GlyphPositions;
            if (infos.Length == 0) return;
            bool reverse = buffer.Direction == Hb.Direction.RightToLeft;
            int begin = result.Count;
            for (int index = 0; index < infos.Length;)
            {
                int first = index++;
                while (index < infos.Length && infos[index].Cluster == infos[first].Cluster) index++;
                float advance = 0;
                var glyphs = new PositionedGlyph[index - first];
                for (int offset = first; offset < index; offset++)
                {
                    var position = positions[offset];
                    glyphs[offset - first] = new((ushort)infos[offset].Codepoint, new(advance + position.XOffset * scale, -position.YOffset * scale));
                    advance += position.XAdvance * scale;
                }
                result.Add(new((int)infos[first].Cluster, 0, source.Span with { Width = Math.Max(0, advance) }, glyphs));
            }
            if (reverse) result.Reverse(begin, result.Count - begin);
            int logicalPart = firstPart;
            for (int index = begin; index < result.Count; index++)
            {
                var item = result[index];
                int start = index == begin ? source.Start : item.Start;
                int next = index + 1 < result.Count ? result[index + 1].Start : end;
                while (logicalPart + 1 < endPart && parts[logicalPart + 1].Start < next) logicalPart++;
                result[index] = item with { Start = start, Length = next - start,
                    Span = item.Span with { Text = text[start..next], SourceEnd = parts[logicalPart].Span.SourceEnd } };
            }
        }

        private ShapingFont? ShapeFont(SKTypeface typeface)
        {
            if (_shapingFonts.TryGetValue(typeface, out var cached)) return cached;
            using var stream = typeface.OpenStream(out int index);
            ShapingFont? result = null;
            if (stream is { HasLength: true, Length: > 0 and <= FingerprintByteLimit })
            {
                byte[] bytes = new byte[stream.Length];
                if (stream.Read(bytes, bytes.Length) == bytes.Length)
                {
                    using var blob = CopyFontBlob(bytes);
                    using var face = new Hb.Face(blob, (uint)index);
                    if (face.UnitsPerEm > 0)
                    {
                        var font = new Hb.Font(face);
                        font.SetFunctionsOpenType();
                        font.SetScale((int)face.UnitsPerEm, (int)face.UnitsPerEm);
                        result = new(font, face.UnitsPerEm);
                    }
                }
            }
            _shapingFonts.Add(typeface, result);
            return result;
        }

        private static Hb.Blob CopyFontBlob(byte[] bytes)
        {
            // HarfBuzz retains the bytes after shaping is initialized. Give its blob an owned copy.
            var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try { return new Hb.Blob(pin.AddrOfPinnedObject(), bytes.Length, Hb.MemoryMode.Duplicate); }
            finally { pin.Free(); }
        }

        private void DisposeShapingFonts()
        {
            foreach (var font in _shapingFonts.Values) font?.Font.Dispose();
        }

        private static bool CanBreakAfter(ComplexCluster cluster, ComplexCluster next) =>
            cluster.Span.Picture is not null || next.Span.Picture is not null || cluster.Span.Equation is not null || next.Span.Equation is not null ||
            cluster.Span.Text.Length > 0 && (char.IsWhiteSpace(cluster.Span.Text[0]) || cluster.Span.Text is "-" or "/" ||
                cluster.Span.Text.EnumerateRunes().Any(rune => IsEastAsian(rune.Value)));

        private static WordGlyph[] ClusterSpacing(List<ComplexCluster> clusters, TextTypography? typography,
            TextPunctuationCompression? compression, TextDocumentGrid? characterGrid)
        {
            var result = new WordGlyph[clusters.Count];
            int previousPair = 0;
            bool continuation = false;
            for (int index = 0; index < clusters.Count; index++)
            {
                var span = clusters[index].Span;
                var rune = span.Text.EnumerateRunes().FirstOrDefault();
                int pair = rune.Value is 0x2014 or 0x2026 ? rune.Value : 0;
                continuation = pair != 0 && pair == previousPair && !continuation;
                previousPair = pair;
                bool chinese = IsChineseLayoutCharacter(rune);
                bool compressible = Contains(CompressiblePunctuation, rune);
                SKRect ink = default;
                if (compressible) span.Font!.MeasureText(span.Text, out ink);
                var glyph = new WordGlyph(span, span.Picture is null && span.Equation is null ? ClassifyWordCharacter(rune, chinese, continuation) : WordCharacter.Picture,
                    chinese, compressible, ink);
                result[index] = index == 0 ? glyph : glyph with { GapBefore = WordSpacing(result[index - 1], glyph, typography, compression, characterGrid) };
            }
            return result;
        }

        private static TextLine JoinComplexLines(TextLine[] lines, float points)
        {
            var paragraph = new StringBuilder();
            var clusters = new List<ComplexCluster>();
            foreach (var line in lines)
            foreach (var cluster in line.Complex!.Clusters)
            {
                int offset = paragraph.Length;
                if (cluster.Span.Picture is not null || cluster.Span.Equation is not null) paragraph.Append('\uFFFC');
                else paragraph.Append(cluster.Span.Text);
                clusters.Add(cluster with { Start = offset, Length = paragraph.Length - offset });
            }
            using var bidi = UnicodeBidi.Open(paragraph.ToString());
            return BuildComplexLine(clusters, null, bidi, 0, clusters.Count, points, lines[^1].EndsParagraph, keepExistingSpacing: true)
                with { SourceEnd = lines[^1].SourceEnd };
        }

        private static TextLine BuildComplexLine(List<ComplexCluster> all, WordGlyph[]? spacing, UnicodeBidi? bidi,
            int start, int end, float defaultPoints, bool endsParagraph, bool keepExistingSpacing = false)
        {
            var clusters = new ComplexCluster[end - start];
            var spans = new List<GlyphPiece>(clusters.Length);
            float width = 0, ascent = defaultPoints, descent = defaultPoints * .3f;
            int slots = 0;
            for (int index = start; index < end; index++)
            {
                var cluster = all[index];
                bool next = index + 1 < end;
                var span = keepExistingSpacing ? cluster.Span : cluster.Span with
                {
                    GapAfter = cluster.Span.GapAfter + (next && spacing is not null ? spacing[index + 1].GapBefore : 0),
                    JustifyAfter = next && !endsParagraph && (spacing is not null ? CanJustify(spacing[index], spacing[index + 1]) : cluster.Span.Text == " ")
                };
                clusters[index - start] = cluster with { Span = span };
                spans.Add(span);
                width += span.Advance(0);
                if (span.JustifyAfter) slots++;
                if (span.Picture is { } picture) ascent = Math.Max(ascent, (float)picture.Frame.Height);
                if (span.Equation is { } equation)
                {
                    ascent = Math.Max(ascent, equation.Above);
                    descent = Math.Max(descent, equation.Below);
                }
                if (span.Font is not { } font) continue;
                var metrics = font.Metrics;
                ascent = Math.Max(ascent, -metrics.Ascent);
                descent = Math.Max(descent, metrics.Descent + Math.Max(0, metrics.Leading));
            }
            var last = clusters[^1];
            var visual = bidi?.LineRuns(clusters[0].Start, last.Start + last.Length);
            var order = VisualClusterOrder(clusters, visual);
            return new(spans, width, ascent, ascent + descent + 1, slots, endsParagraph, new(clusters, order));
        }

        private static int[] VisualClusterOrder(ComplexCluster[] clusters, UnicodeBidi.VisualRun[]? runs)
        {
            if (runs is null) return [.. Enumerable.Range(0, clusters.Length)];
            var order = new int[clusters.Length];
            int written = 0;
            foreach (var run in runs)
            {
                int first = LowerBound(run.Start), end = LowerBound(run.Start + run.Length);
                if (run.RightToLeft)
                    for (int index = end - 1; index >= first; index--) order[written++] = index;
                else
                    for (int index = first; index < end; index++) order[written++] = index;
            }
            return written == order.Length ? order : [.. Enumerable.Range(0, clusters.Length)];

            int LowerBound(int position)
            {
                int lo = 0, hi = clusters.Length;
                while (lo < hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    if (clusters[mid].Start < position) lo = mid + 1;
                    else hi = mid;
                }
                return lo;
            }
        }

        private void DrawComplexLine(SKCanvas canvas, ComplexLine line, float left, float baseline, float expansion)
        {
            var offsets = line.Offsets(expansion);
            for (int start = 0; start < line.Clusters.Length;)
            {
                var cluster = line.Clusters[start];
                var span = cluster.Span;
                if (span.Picture is { } picture)
                {
                    DrawTextPicture(canvas, left + offsets[start], baseline - (float)picture.Frame.Height, picture);
                    start++;
                    continue;
                }
                if (span.Equation is { } equation)
                {
                    DrawEquation(canvas, equation, left + offsets[start], baseline);
                    start++;
                    continue;
                }
                SetPaint(span.Color);
                if (cluster.Glyphs is null)
                {
                    if (span.NoteId is { } note) DrawNoteReference(canvas, note, span, left + offsets[start], baseline);
                    else canvas.DrawText(span.Text, left + offsets[start], baseline, SKTextAlign.Left, span.Font!, _paint);
                    Underline(start++);
                    continue;
                }
                int end = start, glyphCount = 0, bytes = 0;
                while (end < line.Clusters.Length && line.Clusters[end] is { Glyphs: { } glyphs } same &&
                    same.Span.Font == span.Font && same.Span.Color == span.Color)
                {
                    bytes += Encoding.UTF8.GetByteCount(same.Span.Text);
                    glyphCount += glyphs.Length;
                    end++;
                }
                using var builder = new SKTextBlobBuilder();
                var raw = builder.AllocateRawPositionedTextRun(span.Font!, glyphCount, bytes);
                int glyphOffset = 0, textOffset = 0;
                // Preserve logical cluster order for PDF ActualText while positioning glyphs in visual order.
                for (int index = start; index < end; index++)
                {
                    var item = line.Clusters[index];
                    foreach (var glyph in item.Glyphs!)
                    {
                        raw.Glyphs[glyphOffset] = glyph.Id;
                        raw.Positions[glyphOffset] = new(offsets[index] + glyph.Position.X, glyph.Position.Y);
                        raw.Clusters[glyphOffset++] = (uint)textOffset;
                    }
                    textOffset += Encoding.UTF8.GetBytes(item.Span.Text, raw.Text[textOffset..]);
                }
                using var blob = builder.Build();
                canvas.DrawText(blob, left, baseline, _paint);
                for (int index = start; index < end; index++) Underline(index);
                start = end;
            }

            void Underline(int index)
            {
                if (line.Clusters[index].Span is not { Underline: true } span) return;
                float x = left + offsets[index];
                canvas.DrawLine(x, baseline + 1.5f, x + span.Width, baseline + 1.5f, _paint);
            }
        }

        private static int ScriptGroup(string element)
        {
            Rune rune = element.EnumerateRunes().First();
            if (!Rune.IsLetter(rune)) return 0;
            return rune.Value switch
            {
                >= 0x0590 and <= 0x05FF or >= 0xFB1D and <= 0xFB4F => 0x0590,
                >= 0x0600 and <= 0x06FF or >= 0x0750 and <= 0x077F or >= 0x0870 and <= 0x08FF or >= 0xFB50 and <= 0xFEFC => 0x0600,
                >= 0x0700 and <= 0x074F or >= 0x0860 and <= 0x086F => 0x0700,
                >= 0x0900 and <= 0x109F => rune.Value & ~0x7F,
                >= 0x1780 and <= 0x17FF => 0x1780,
                >= 0x1800 and <= 0x18AF => 0x1800,
                _ => IsEastAsian(rune.Value) ? 0x4E00 : 1
            };
        }

        private sealed record ShapingFont(Hb.Font Font, float UnitsPerEm);
        private sealed record ComplexParagraph(string Text, List<ComplexInput> Inputs, int HardBreakEnd);
        private readonly record struct ComplexInput(int Start, int Length, GlyphPiece Span, int Script);
        private readonly record struct PositionedGlyph(ushort Id, SKPoint Position);
        private sealed record ComplexCluster(int Start, int Length, GlyphPiece Span, PositionedGlyph[]? Glyphs);

        private sealed record ComplexLine(ComplexCluster[] Clusters, int[] VisualOrder)
        {
            public float[] Offsets(float expansion)
            {
                var offsets = new float[Clusters.Length];
                float position = 0;
                foreach (int index in VisualOrder)
                {
                    offsets[index] = position;
                    position += Clusters[index].Span.Advance(expansion);
                }
                return offsets;
            }
        }
    }
}
