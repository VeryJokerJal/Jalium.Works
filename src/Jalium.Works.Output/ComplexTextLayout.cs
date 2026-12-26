using System.Globalization;
using System.Numerics;
using System.Runtime.Versioning;
using System.Text;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    private sealed partial class PageRenderer
    {
        private Dictionary<ManagedOpenTypeFace, WindowsFontIdentity.TextShaper.Face?>? _windowsManagedShapingFaces;
        private WindowsFontIdentity.TextShaper? _windowsTextShaper;
        private bool _checkedWindowsTextShaper;

        private static bool UsesComplexLayout(IReadOnlyList<TextPiece> pieces) =>
            pieces.Any(piece => NeedsComplexTextLayout(piece.Text));

        private static bool NeedsComplexTextLayout(string text) =>
            text.EnumerateRunes().Any(rune => rune.Value is >= 0x0590 and <= 0x109F or >= 0x1780 and <= 0x18AF or
                >= 0x200E and <= 0x200F or >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069 or
                >= 0xFB1D and <= 0xFDFF or >= 0xFE70 and <= 0xFEFC or 0x061C);

        private IEnumerable<TextLine> ComplexLines(IReadOnlyList<TextPiece> pieces, float width, float defaultPoints,
            float pictureHeight, Func<float>? lineWidth, bool measureFloating, bool chineseLayout = false,
            TextTypography? typography = null, TextPunctuationCompression? compression = null, TextDocumentGrid? characterGrid = null,
            WordTabLayout? tabs = null, bool? rightToLeft = null)
        {
            foreach (var paragraph in ComplexParagraphs(pieces, tabs is not null))
            {
                var bidi = UnicodeBidi.Open(paragraph.Text, rightToLeft switch
                {
                    true => 1, false => 0, null => UnicodeBidi.AutomaticParagraphLevel
                });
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
                for (int index = 0; index < clusters.Count; index++)
                {
                    var span = clusters[index].Span;
                    if ((span.CharacterSpacing != 0 || span.Phonetic is not null) && span.Text != "\t")
                        clusters[index] = clusters[index] with { Span = ApplyCharacterSpacing(span, new StringInfo(span.Text).LengthInTextElements) };
                }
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
                        float gap = end > start && spacing is not null ? spacing[end].GapBefore : 0;
                        if (tabs is not null && cluster.Span.Text == "\t")
                            clusters[end] = cluster = cluster with
                            {
                                Span = SetWordTab(cluster.Span, tabs, clusters, spacing, bidi, rightToLeft == true, end, advance + gap, width, pictureHeight)
                            };
                        advance += cluster.Span.Advance(0) + gap;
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
                    var line = BuildComplexLine(clusters, spacing, bidi, start, visibleEnd, defaultPoints, end == clusters.Count);
                    yield return line with
                    {
                        SourceEnd = sourceEnd,
                        JustificationSlots = line.Spans.Any(span => span.Text == "\t") ? 0 : line.JustificationSlots
                    };
                    start = end;
                }
            }
        }

        private IEnumerable<ComplexParagraph> ComplexParagraphs(IReadOnlyList<TextPiece> pieces, bool preserveTabs)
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
                        SourceEnd: piece.SourceStart < 0 ? -1 : piece.SourceStart + 1, Equation: equation,
                        SourceStart: piece.SourceStart, Link: piece.Link), 0));
                    text.Append(TextEquation.Anchor);
                    continue;
                }
                if (piece.Picture is { } picture)
                {
                    inputs.Add(new(text.Length, 1, new GlyphPiece("", 0, null, FixedPageColor.Transparent, false, picture,
                        SourceEnd: piece.ContentControl is not null && piece.SourceStart >= 0 ? piece.SourceStart + 1 : piece.SourceStart,
                        SourceStart: piece.SourceStart, Link: piece.Link), 0));
                    text.Append('\uFFFC');
                    continue;
                }
                foreach (var (value, sourceStart, sourceEnd) in SourceElements(piece))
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
                    if (element == "\t" && !preserveTabs) element = "    ";
                    var font = Font(piece, element == "\t" ? " " : element, shaping: true);
                    inputs.Add(new(text.Length, element.Length, new GlyphPiece(element, 0, font, piece.Color, piece.Underline,
                        SourceEnd: sourceEnd, NoteId: piece.NoteId, SnapToGrid: piece.SnapToGrid, SourceStart: sourceStart, Link: piece.Link,
                        RevisionMark: piece.RevisionMark, PrintAnnotation: piece.AnnotationAt >= 0, WorksheetFormat: piece.WorksheetFormat,
                        Highlight: piece.Highlight, CharacterSpacing: piece.CharacterSpacing, BaselineShift: piece.BaselineShift, Emphasis: piece.Emphasis,
                        Phonetic: piece.Phonetic,
                        SourceDiscontinuity: piece.SourceDiscontinuity && sourceStart == piece.SourceStart), ScriptGroup(element)));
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
                if (source.Span.Text == "\t" || source.Span.NoteId.HasValue || source.Span.Font is not { } font)
                {
                    result.Add(new(source.Start, source.Length, source.Span with { Width = source.Span.Text == "\t" ? 0 : fontWidth(source.Span) }, null));
                    start++;
                    continue;
                }
                int finish = start + 1, script = source.Script;
                byte level = levels?[source.Start] ?? 0;
                while (finish < parts.Count)
                {
                    var next = parts[finish];
                    var previous = parts[finish - 1].Span;
                    if (next.Span.SourceDiscontinuity ||
                        previous.SourceEnd >= 0 && next.Span.SourceStart >= 0 && previous.SourceEnd != next.Span.SourceStart ||
                        next.Span.Text == "\t" || next.Span.NoteId.HasValue || next.Span.Font != font || next.Span.Color != source.Span.Color ||
                        next.Span.Underline != source.Span.Underline || next.Span.WorksheetFormat != source.Span.WorksheetFormat ||
                        !ReferenceEquals(next.Span.Phonetic, source.Span.Phonetic) ||
                        next.Span.Emphasis != source.Span.Emphasis || next.Span.Highlight != source.Span.Highlight || next.Span.CharacterSpacing != source.Span.CharacterSpacing ||
                        next.Span.BaselineShift != source.Span.BaselineShift || next.Span.SnapToGrid != source.Span.SnapToGrid || !ReferenceEquals(next.Span.Link, source.Span.Link) ||
                        !ReferenceEquals(next.Span.RevisionMark, source.Span.RevisionMark) || next.Span.PrintAnnotation != source.Span.PrintAnnotation ||
                        (levels?[next.Start] ?? 0) != level || script != 0 && next.Script != 0 && next.Script != script)
                        break;
                    if (script == 0) script = next.Script;
                    finish++;
                }
                int endOffset = parts[finish - 1].Start + parts[finish - 1].Length;
                bool rightToLeft = (level & 1) != 0;
                if (!TryShapeRun(paragraph.Text, parts, start, finish, endOffset, script, rightToLeft, font, result))
                {
                    if (font.Managed?.PermitsSubstitution != true) throw new ManagedWordFontUnavailableException();
                    if (script != 0 && script != 1 && script != 0x4E00)
                        throw new NotSupportedException("所选字体或文字超出当前复杂文字整形支持范围。");
                    for (int index = start; index < finish; index++)
                    {
                        var item = parts[index];
                        result.Add(new(item.Start, item.Length, item.Span with { Width = fontWidth(item.Span) }, null));
                    }
                }
                start = finish;
            }
            return result;

            static float fontWidth(GlyphPiece span) => span.Font?.MeasureText(span.Text) ?? 0;
        }

        private bool TryShapeRun(string text, List<ComplexInput> parts, int first, int endPart, int end, int script,
            bool rightToLeft, PageTextFont font, List<ComplexCluster> result)
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063) && font.Managed is { PermitsSubstitution: true } portable &&
                PrefersWindowsShaping(script, rightToLeft, portable.Face))
                return TryShapeWindows(text, parts, first, endPart, end, rightToLeft, font, result) ||
                    TryShapeManaged(text, parts, first, endPart, end, script, rightToLeft, font, result);

            return TryShapeManaged(text, parts, first, endPart, end, script, rightToLeft, font, result) ||
                OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063) &&
                TryShapeWindows(text, parts, first, endPart, end, rightToLeft, font, result);
        }

        private bool TryShapeManaged(string text, List<ComplexInput> parts, int firstPart, int endPart, int end,
            int script, bool rightToLeft, PageTextFont font, List<ComplexCluster> result)
        {
            var shapingScript = script switch
            {
                0 => OpenTypeShapingScript.Common,
                1 => OpenTypeShapingScript.Latin,
                0x0590 => OpenTypeShapingScript.Hebrew,
                0x0600 => OpenTypeShapingScript.Arabic,
                0x0900 => OpenTypeShapingScript.Devanagari,
                0x0980 => OpenTypeShapingScript.Bengali,
                0x0A00 => OpenTypeShapingScript.Gurmukhi,
                0x0A80 => OpenTypeShapingScript.Gujarati,
                0x0B80 => OpenTypeShapingScript.Tamil,
                0x0E00 => OpenTypeShapingScript.Thai,
                0x0E80 => OpenTypeShapingScript.Lao,
                _ => (OpenTypeShapingScript?)null
            };
            if (shapingScript is null) return false;
            var face = font.Managed?.Face;
            int start = parts[firstPart].Start;
            if (face is null || !ManagedOpenTypeShaper.TryShape(face, text, start, end - start, shapingScript.Value, rightToLeft,
                out var glyphs, token)) return false;
            AppendGlyphClusters(text, parts, firstPart, endPart, end, glyphs, rightToLeft, font.Size / face.UnitsPerEm, result);
            return true;
        }

        [SupportedOSPlatform("windows")]
        private bool TryShapeWindows(string text, List<ComplexInput> parts, int firstPart, int endPart, int end,
            bool rightToLeft, PageTextFont font, List<ComplexCluster> result)
        {
            // An isolated system run cannot resolve joining across a style boundary.
            if (firstPart > 0 && NeedsNeighborContext(parts[firstPart - 1], parts[firstPart]) ||
                endPart < parts.Count && NeedsNeighborContext(parts[endPart - 1], parts[endPart])) return false;
            if (!_checkedWindowsTextShaper)
            {
                _checkedWindowsTextShaper = true;
                WindowsFontIdentity.TextShaper.TryCreate(out _windowsTextShaper);
            }
            if (_windowsTextShaper is not { } shaper || font.Managed is not { } managed) return false;
            var windowsFace = OpenWindowsShapingFace(shaper, managed.Face);
            if (windowsFace is null) return false;

            int start = parts[firstPart].Start, scriptAt = start;
            for (int index = firstPart; index < endPart; index++)
                if (parts[index].Script != 0)
                {
                    scriptAt = parts[index].Start;
                    break;
                }
            if (!shaper.TryShape(windowsFace, text.AsSpan(start, end - start), scriptAt - start,
                rightToLeft, font.Size, (culture ?? CultureInfo.CurrentCulture).Name, out var run) || !HasValidWindowsClusters(run)) return false;
            for (int index = firstPart; index < endPart; index++)
            {
                // The visual line breaker may only split between the original text elements.
                if (parts[index].Span.Text == "    ") continue; // A tab is expanded to separate spaces before shaping.
                int offset = parts[index].Start - start;
                for (int unit = 1; unit < parts[index].Length; unit++)
                    if (run.Map[offset + unit] != run.Map[offset]) return false;
            }

            int resultStart = result.Count;
            float cursor = rightToLeft ? run.Advances.Sum() : 0;
            var source = parts[firstPart];
            for (int offset = 0; offset < run.Map.Length;)
            {
                int first = offset++;
                while (offset < run.Map.Length && run.Map[offset] == run.Map[first]) offset++;
                int glyphStart = run.Map[first], glyphEnd = offset < run.Map.Length ? run.Map[offset] : run.Glyphs.Length;
                float width = 0;
                for (int index = glyphStart; index < glyphEnd; index++) width += run.Advances[index];
                float left = rightToLeft ? cursor - width : cursor;
                var glyphs = new PositionedGlyph[glyphEnd - glyphStart];
                for (int index = 0; index < glyphs.Length; index++)
                {
                    int glyph = rightToLeft ? glyphEnd - 1 - index : glyphStart + index;
                    var origin = run.Origins[glyph];
                    glyphs[index] = new(run.Glyphs[glyph], new(origin.X - left, origin.Y), run.Advances[glyph]);
                }
                cursor += rightToLeft ? -width : width;
                result.Add(new(start + first, 0, source.Span with { Width = width }, glyphs));
            }
            CompleteGlyphClusters(text, parts, firstPart, endPart, end, result, resultStart);
            return true;
        }

        [SupportedOSPlatform("windows")]
        private WindowsFontIdentity.TextShaper.Face? OpenWindowsShapingFace(WindowsFontIdentity.TextShaper shaper, ManagedOpenTypeFace face)
        {
            var faces = _windowsManagedShapingFaces ??= [];
            if (faces.TryGetValue(face, out var cached)) return cached;
            shaper.TryOpenFont(face.SourceData.Span, face.CollectionIndex, out var opened);
            faces.Add(face, opened);
            return opened;
        }

        private static bool PrefersWindowsShaping(int script, bool rightToLeft, ManagedOpenTypeFace face)
        {
            if (script is 0 or 1 or 0x0590 or 0x0600 or 0x0900 or 0x0980 or 0x0C80 or 0x0D00)
                return true;
            if (rightToLeft || face.Weight != 400 || face.Width != 5 || face.Italic) return false;

            // These faces have matching glyph placements and original text clusters for these scripts.
            return script switch
            {
                0x0A00 or 0x0A80 or 0x0B00 or 0x0B80 or 0x0C00 or 0x0D80 => face.FamilyName == "Nirmala UI",
                0x0E00 => face.FamilyName is "Leelawadee UI" or "Tahoma",
                0x0E80 or 0x1780 => face.FamilyName == "Leelawadee UI",
                0x1000 => face.FamilyName == "Myanmar Text",
                _ => false
            };
        }

        private static bool NeedsNeighborContext(ComplexInput left, ComplexInput right)
        {
            if (left.Script != 0 && right.Script != 0 && left.Script != right.Script ||
                left.Span.Text.Length == 0 || right.Span.Text.Length == 0) return false;
            return MayConnect(left.Span.Text.EnumerateRunes().Last()) && MayConnect(right.Span.Text.EnumerateRunes().First());

            static bool MayConnect(Rune rune) => Rune.IsLetter(rune) || rune.Value is 0x200C or 0x200D ||
                Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
        }

        private static bool HasValidWindowsClusters(WindowsGlyphRun run)
        {
            if (run.Map.Length == 0 || run.Map[0] != 0) return false;
            int current = 0;
            foreach (ushort start in run.Map)
            {
                if (start < current || start >= run.Glyphs.Length) return false;
                current = start;
            }
            for (int index = 0; index < run.Glyphs.Length; index++)
                if (run.Glyphs[index] == 0 || !float.IsFinite(run.Advances[index]) || run.Advances[index] < 0 ||
                    !float.IsFinite(run.Origins[index].X) || !float.IsFinite(run.Origins[index].Y)) return false;
            return true;
        }

        private static void AppendGlyphClusters(string text, List<ComplexInput> parts, int firstPart, int endPart, int end,
            ReadOnlySpan<OpenTypeShapedGlyph> positioned, bool reverse, float scale, List<ComplexCluster> result)
        {
            if (positioned.IsEmpty) return;
            var source = parts[firstPart];
            int begin = result.Count;
            for (int index = 0; index < positioned.Length;)
            {
                int first = index++;
                while (index < positioned.Length && positioned[index].Cluster == positioned[first].Cluster) index++;
                float advance = 0;
                var glyphs = new PositionedGlyph[index - first];
                for (int offset = first; offset < index; offset++)
                {
                    var position = positioned[offset];
                    float glyphAdvance = position.Advance * scale;
                    glyphs[offset - first] = new(position.Id, new(advance + position.XOffset * scale, -position.YOffset * scale),
                        glyphAdvance);
                    advance += glyphAdvance;
                }
                result.Add(new(positioned[first].Cluster, 0, source.Span with { Width = Math.Max(0, advance) }, glyphs));
            }
            if (reverse) result.Reverse(begin, result.Count - begin);
            CompleteGlyphClusters(text, parts, firstPart, endPart, end, result, begin);
        }

        private static void CompleteGlyphClusters(string text, List<ComplexInput> parts, int firstPart, int endPart, int end,
            List<ComplexCluster> result, int begin)
        {
            int logicalPart = firstPart;
            for (int index = begin; index < result.Count; index++)
            {
                var item = result[index];
                int start = index == begin ? parts[firstPart].Start : item.Start;
                int next = index + 1 < result.Count ? result[index + 1].Start : end;
                while (logicalPart + 1 < endPart && parts[logicalPart + 1].Start <= start) logicalPart++;
                int sourceStart = parts[logicalPart].Span.SourceStart;
                while (logicalPart + 1 < endPart && parts[logicalPart + 1].Start < next) logicalPart++;
                result[index] = item with { Start = start, Length = next - start,
                    Span = item.Span with { Text = text[start..next], SourceStart = sourceStart, SourceEnd = parts[logicalPart].Span.SourceEnd } };
            }
        }

        private void DisposeShapingFonts()
        {
            if (OperatingSystem.IsWindows()) _windowsTextShaper?.Dispose();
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
                PageTextInk ink = default;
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
            var bidi = UnicodeBidi.Open(paragraph.ToString());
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
                IncludeTextMetrics(span, font, ref ascent, ref descent);
            }
            var last = clusters[^1];
            var visual = bidi?.LineRuns(clusters[0].Start, last.Start + last.Length);
            var (order, rightToLeft) = VisualClusterOrder(clusters, visual);
            return new(spans, width, ascent, ascent + descent + 1, slots, endsParagraph,
                new(clusters, order, rightToLeft, bidi?.ParagraphRightToLeft == true));
        }

        private static (int[] Order, bool[]? RightToLeft) VisualClusterOrder(ComplexCluster[] clusters, UnicodeBidi.VisualRun[]? runs)
        {
            if (runs is null) return ([.. Enumerable.Range(0, clusters.Length)], null);
            var order = new int[clusters.Length];
            bool[]? rightToLeft = null;
            int written = 0;
            foreach (var run in runs)
            {
                int first = LowerBound(run.Start), end = LowerBound(run.Start + run.Length);
                if (run.RightToLeft)
                {
                    rightToLeft ??= new bool[clusters.Length];
                    Array.Fill(rightToLeft, true, first, end - first);
                    for (int index = end - 1; index >= first; index--) order[written++] = index;
                }
                else
                    for (int index = first; index < end; index++) order[written++] = index;
            }
            return written == order.Length ? (order, rightToLeft) : ([.. Enumerable.Range(0, clusters.Length)], null);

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

        private void DrawComplexLine(FixedPageCanvas canvas, ComplexLine line, float left, float baseline, float expansion,
            Action<GlyphPiece>? beginSpan)
        {
            var offsets = line.Offsets(expansion);
            for (int index = 0; index < line.Clusters.Length; index++)
            {
                var cluster = line.Clusters[index];
                var span = cluster.Span;
                beginSpan?.Invoke(span);
                float x = left + offsets[index];
                if (span.Text == "\t")
                {
                    foreach (var mark in WordTabMarks(span, x, baseline)) Fill(canvas, mark, span.Color);
                    DrawRevisionMark(canvas, span, x, baseline);
                    continue;
                }
                if (span.Picture is { } picture)
                {
                    DrawTextPicture(canvas, x, baseline - (float)picture.Frame.Height, picture);
                    continue;
                }
                if (span.Equation is { } equation)
                {
                    DrawEquation(canvas, equation, x, baseline);
                    continue;
                }
                float textBaseline = baseline + span.BaselineShift;
                if (cluster.Glyphs is { Length: > 0 } shaped && span.Font?.Managed is { } font)
                {
                    var glyphs = NativeTextPdfSink.PlaceShaped(shaped, span.Text, x + span.ReadingInset, textBaseline);
                    canvas.DrawGlyphs(font, glyphs, span.Color, glyphs.Length > 1 || glyphs[0].Y != textBaseline ? span.Text : null, textBaseline);
                }
                else if (cluster.Glyphs is null)
                {
                    if (span.NoteId is { } note) DrawNoteReference(canvas, note, span, x, baseline);
                    else canvas.DrawText(span.Text, span.Font!, x + span.ReadingInset, textBaseline, span.Color);
                }
                if (span.Underline)
                    canvas.DrawLine(x, textBaseline + 1.5f, x + span.Width, textBaseline + 1.5f, new(span.Color));
                DrawRevisionMark(canvas, span, x, baseline);
            }
        }

        private static int ScriptGroup(string element)
        {
            foreach (var item in element.EnumerateRunes())
                if (item.Value is >= 0x0900 and <= 0x0AFF or >= 0x0B80 and <= 0x0BFF or >= 0x0E00 and <= 0x0EFF &&
                    Rune.GetUnicodeCategory(item) is UnicodeCategory.OtherLetter or UnicodeCategory.DecimalDigitNumber or
                        UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
                    return item.Value & ~0x7F;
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

        private sealed record ComplexParagraph(string Text, List<ComplexInput> Inputs, int HardBreakEnd);
        private readonly record struct ComplexInput(int Start, int Length, GlyphPiece Span, int Script);
        private readonly record struct PositionedGlyph(ushort Id, Vector2 Position, float Advance);
        private sealed record ComplexCluster(int Start, int Length, GlyphPiece Span, PositionedGlyph[]? Glyphs);

        private sealed record ComplexLine(ComplexCluster[] Clusters, int[] VisualOrder, bool[]? RightToLeft, bool ParagraphRightToLeft)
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
