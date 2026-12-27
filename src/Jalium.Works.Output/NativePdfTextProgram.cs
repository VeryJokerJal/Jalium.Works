using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Jalium.Works.Output;

/// <summary>Interprets supported PDF text streams without executing document content.</summary>
internal sealed class NativePdfTextProgram(byte[] bytes, NativePdfReadBudget budget, CancellationToken token,
    NativePdfTextResources pageResources, NativePdfTextClip? clip, bool recordPageEvidence, int pageRotation,
    bool inspectOcrText = false, bool recordReplayLayout = false)
{
    private const int MaximumCharacters = 500_000;
    private const int MaximumSelectionGlyphs = 250_000;
    private const int MaximumFormDepth = 16;
    private const int MaximumFormInvocations = 1_024;
    private const int MaximumExpandedFormBytes = 16 * 1024 * 1024;
    private const int MaximumMarkedDepth = 32;
    private readonly StringBuilder _text = new();
    private readonly Stack<(NativePdfTextMatrix Transform, TextState Text)> _saved = new();
    private readonly List<Operand> _arguments = new(6);
    private readonly List<NativePdfTextGlyph>? _glyphs = clip is not null || recordReplayLayout ? [] : null;
    private readonly HashSet<NativePdfReference> _activeForms = [];
    private readonly NativePdfTextResources _pageResources = pageResources;
    private byte[] _content = bytes;
    private NativePdfTextResources _resources = pageResources;
    private int _formInvocations, _expandedFormBytes;
    private NativePdfTextMatrix _transform = NativePdfTextMatrix.Identity;
    private NativePdfTextMatrix _textMatrix, _lineMatrix;
    private TextState _state = new(null, 0, 1, 0, 0, 0, 0);
    private NativePdfHorizontalText? _advancingText;
    private DocumentOutput.RotatedPdfTextAccumulator? _rotatedText;
    private List<NativePdfTextGlyph>? _verticalCopyGlyphs;
    private bool _hasRotatedAdvances, _hasHorizontalCopyText;
    private bool? _usesAdvancingFont;
    private bool _inText, _positioned, _requiresAdvancingFont;
    private int _markedDepth, _searchCharacters;
    private string? _actualText;
    private bool _actualGlyphSeen;
    private NativePdfTextGlyph? _positionedActualTextCluster;
    private bool _ocrTextPresent;
    private Baseline? _firstMarkedGlyph, _lastMarkedGlyph, _line;
    private bool _hasSubpath, _pathHasSegments;
    internal int ImageCount { get; private set; }
    internal int PathCount { get; private set; }

    internal string Read()
    {
        Parse();
        if (_verticalCopyGlyphs is { Count: > 0 } vertical) return DocumentOutput.CopyVerticalPdfText(vertical, token);
        if ((pageRotation != 0 || _hasRotatedAdvances) && _rotatedText is not null) return _rotatedText.Read();
        return _advancingText?.Read() ?? _text.ToString();
    }

    internal IReadOnlyList<NativePdfTextGlyph> ReadGlyphs()
    {
        Parse();
        return _glyphs!;
    }

    internal bool ReadOcrTextPresence()
    {
        Parse();
        return _ocrTextPresent;
    }

    private void Parse(int graphicsBase = 0, int markedBase = 0)
    {
        var stream = new NativePdfStructureCursor(_content, 0, _content.Length, budget);
        while (!stream.AtEnd)
        {
            byte next = stream.Next;
            switch (next)
            {
                case (byte)'/':
                    Push(new(OperandKind.Name, Text: stream.ReadName()));
                    break;
                case (byte)'<':
                    var kind = stream.AtDictionary ? OperandKind.Dictionary : OperandKind.String;
                    Push(new(kind, Range: ReadRawValue(ref stream)));
                    break;
                case (byte)'(':
                    Push(new(OperandKind.String, Range: ReadRawValue(ref stream)));
                    break;
                case (byte)'[':
                    Push(new(OperandKind.Array, Range: ReadRawValue(ref stream)));
                    break;
                case (byte)'+' or (byte)'-' or (byte)'.' or >= (byte)'0' and <= (byte)'9':
                    Push(new(OperandKind.Number, Number: stream.ReadReal()));
                    break;
                default:
                    Execute(stream.ReadOperator(), graphicsBase, markedBase);
                    _arguments.Clear();
                    break;
            }
        }
        if (_inText || _actualText is not null || _saved.Count != graphicsBase || _markedDepth != markedBase ||
            _arguments.Count != 0 || _hasSubpath)
            throw NativePdfStructure.Invalid();
        clip?.VerifyComplete();
        token.ThrowIfCancellationRequested();
    }

    private void Execute(string operation, int graphicsBase, int markedBase)
    {
        if (_actualText is not null && operation is not ("BT" or "ET" or "Tf" or "Tm" or "Tj" or "TJ" or
            "Td" or "TD" or "T*" or "'" or "\"" or "Tc" or "Tw" or "Tz" or "TL" or "Ts" or "Tr" or "EMC"))
            throw NativePdfStructure.Invalid();
        switch (operation)
        {
            case "BT":
                RequireOutsideText();
                RequireCount(0);
                _inText = true;
                _textMatrix = _lineMatrix = NativePdfTextMatrix.Identity;
                _positioned = false;
                return;
            case "ET":
                RequireText();
                RequireCount(0);
                _inText = false;
                return;
            case "Tf":
                RequireText();
                RequireCount(2);
                double points = Number(1);
                if (points <= 0) throw NativePdfStructure.Invalid();
                var selected = _resources.Font(Name(0));
                if (inspectOcrText)
                {
                    _state = _state with { Font = selected, Points = points };
                    return;
                }
                bool advances = selected.UsesTextAdvances;
                if ((_usesAdvancingFont is { } previous && advances != previous) || _requiresAdvancingFont && !advances)
                    throw NativePdfStructure.Invalid();
                _usesAdvancingFont = advances;
                if (advances && _glyphs is null)
                {
                    if (pageRotation == 0) _advancingText ??= new();
                    _rotatedText ??= new();
                }
                _state = _state with { Font = selected, Points = points };
                return;
            case "Tm":
                RequireText();
                _textMatrix = _lineMatrix = Matrix();
                _positioned = true;
                return;
            case "Tj":
                RequireText();
                RequireCount(1);
                ShowString(Argument(0, OperandKind.String).Range);
                return;
            case "TJ":
                RequireAdvancingText(1);
                if (_state.Font is null) throw NativePdfStructure.Invalid();
                var range = Argument(0, OperandKind.Array).Range;
                var list = new NativePdfStructureCursor(_content, range.Start, range.End, budget);
                list.OpenArray();
                while (!list.TryCloseArray())
                {
                    if (list.Next is (byte)'(' or (byte)'<') ShowString(ReadRawValue(ref list));
                    else Advance(-list.ReadReal() / 1000 * _state.Points);
                }
                if (!list.AtEnd) throw NativePdfStructure.Invalid();
                return;
            case "Td":
            case "TD":
                RequireAdvancingText(2);
                double dx = Number(0), dy = Number(1);
                if (operation == "TD") _state = _state with { Leading = -dy };
                MoveLine(dx, dy);
                return;
            case "T*":
                RequireAdvancingText(0);
                MoveLine(0, -_state.Leading);
                return;
            case "'":
            case "\"":
                RequireAdvancingText(operation == "'" ? 1 : 3);
                if (operation == "\"")
                    _state = _state with { WordSpacing = Number(0), CharacterSpacing = Number(1) };
                MoveLine(0, -_state.Leading);
                ShowString(Argument(_arguments.Count - 1, OperandKind.String).Range);
                return;
            case "Ts" when _usesAdvancingFont is false && _actualText is not null:
                RequireText();
                RequireCount(1);
                _state = _state with { Rise = Number(0) };
                return;
            case "Tc":
            case "Tw":
            case "Tz":
            case "TL":
            case "Ts":
            case "Tr":
                // Positioned color glyphs can pair vector paint with invisible, tagged logical text.
                if (operation == "Tr" && _actualText is not null && !recordPageEvidence && !recordReplayLayout)
                    RequireCount(1);
                else
                    RequireAdvancingState(1);
                double value = Number(0);
                _state = operation switch
                {
                    "Tc" => _state with { CharacterSpacing = value },
                    "Tw" => _state with { WordSpacing = value },
                    "Tz" when value is > 0 and <= 1000 => _state with { HorizontalScale = value / 100 },
                    "TL" => _state with { Leading = value },
                    "Ts" => _state with { Rise = value },
                    "Tr" when value == 0 => _state with { RenderingMode = 0 },
                    "Tr" when inspectOcrText && value is >= 1 and <= 7 && value == Math.Truncate(value) => _state,
                    "Tr" when value == 3 && _actualText is not null && !recordPageEvidence && !recordReplayLayout =>
                        _state with { RenderingMode = 3 },
                    _ => throw NativePdfStructure.Invalid()
                };
                return;
            case "BMC":
            case "BDC":
                BeginMarkedContent(operation == "BDC");
                return;
            case "EMC":
                RequireCount(0);
                EndMarkedContent(markedBase);
                return;
            case "cs":
            case "CS":
                RequireCount(1);
                _resources.VerifySeparation(Name(0));
                _state = operation == "cs" ? _state with { FillSpot = true } : _state with { StrokeSpot = true };
                return;
            case "scn":
            case "SCN":
                RequireCount(1);
                if (!(operation == "scn" ? _state.FillSpot : _state.StrokeSpot) || Number(0) is < 0 or > 1)
                    throw NativePdfStructure.Invalid();
                return;
            case "g":
            case "G":
            case "rg":
            case "RG":
            case "k":
            case "K":
                RequireCount(operation.Length == 2 ? 3 : operation is "k" or "K" ? 4 : 1);
                _state = operation is "g" or "rg" or "k" ? _state with { FillSpot = false } : _state with { StrokeSpot = false };
                for (int i = 0; i < _arguments.Count; i++) _ = Number(i);
                return;
            case "gs":
                RequireCount(1);
                bool? fillVisible = _resources.VerifyPaint(Name(0));
                if (clip?.Mode == NativePdfTextClipMode.Selection && fillVisible is { } visible)
                    _state = _state with { FillVisible = visible };
                return;
        }
        RequireOutsideText();
        switch (operation)
        {
            case "q":
                RequireCount(0);
                if (_saved.Count >= 64) throw NativePdfStructure.Invalid();
                _saved.Push((_transform, _state));
                clip?.Save();
                break;
            case "Q":
                RequireCount(0);
                if (_saved.Count <= graphicsBase) throw NativePdfStructure.Invalid();
                (_transform, _state) = _saved.Pop();
                clip?.Restore();
                break;
            case "cm":
                _transform = Matrix().Then(_transform);
                break;
            case "d":
                ReadDashPattern();
                break;
            case "sh":
                RequireCount(1);
                _resources.VerifyShading(Name(0));
                if (recordPageEvidence) PathCount++;
                break;
            case "Do":
                RequireCount(1);
                var form = _resources.XObject(Name(0));
                if (form is not null) ReadForm(form);
                else if (recordPageEvidence) ImageCount++;
                break;
            default:
                int count = operation switch
                {
                    "h" or "W" or "W*" or "n" or "F" or "f" or "f*" or "S" or "s" or "B" or "B*" or "b" or "b*" => 0,
                    "w" or "J" or "j" or "M" => 1,
                    "m" or "l" => 2,
                    "re" or "v" or "y" => 4,
                    "c" => 6,
                    _ => throw NativePdfStructure.Invalid()
                };
                RequireCount(count);
                for (int i = 0; i < count; i++) _ = Number(i);
                if (clip is not null) TrackPath(clip, operation);
                break;
        }
    }

    private void ReadDashPattern()
    {
        RequireCount(2);
        var range = Argument(0, OperandKind.Array).Range;
        var list = new NativePdfStructureCursor(_content, range.Start, range.End, budget);
        list.OpenArray();
        bool hasPositiveLength = false, hasEntries = false;
        while (!list.TryCloseArray())
        {
            double length = list.ReadReal();
            if (length < 0) throw NativePdfStructure.Invalid();
            hasEntries = true;
            hasPositiveLength |= length > 0;
        }
        if (!list.AtEnd || hasEntries && !hasPositiveLength || Number(1) < 0) throw NativePdfStructure.Invalid();
    }

    private void ReadForm(NativePdfTextForm form)
    {
        token.ThrowIfCancellationRequested();
        if (_activeForms.Count >= MaximumFormDepth || ++_formInvocations > MaximumFormInvocations ||
            form.Content.Length > MaximumExpandedFormBytes - _expandedFormBytes || !_activeForms.Add(form.Reference))
            throw NativePdfStructure.Invalid();
        _expandedFormBytes += form.Content.Length;

        // A missing form resource dictionary refers to the page's resources. A form invoked through a
        // different scope is ambiguous for older readers that use the invoking object's resources.
        if (form.Resources is null && !ReferenceEquals(_resources, _pageResources)) throw NativePdfStructure.Invalid();
        var placed = form.Matrix.Then(_transform);
        var box = form.Bounds;
        var bottomLeft = placed.Point(box.Left, box.Bottom);
        var bottomRight = placed.Point(box.Right, box.Bottom);
        var topRight = placed.Point(box.Right, box.Top);
        var topLeft = placed.Point(box.Left, box.Top);
        clip?.PushFormBounds(bottomLeft, bottomRight, topRight, topLeft);

        var parent = (_content, _resources, _transform, _textMatrix, _lineMatrix, _state, _positioned, _requiresAdvancingFont);
        _content = form.Content;
        _resources = form.Resources ?? _pageResources;
        _transform = placed;
        _arguments.Clear();
        Parse(_saved.Count, _markedDepth);
        clip?.VerifyFormBoundary();
        clip?.Restore();
        (_content, _resources, _transform, _textMatrix, _lineMatrix, _state, _positioned, _requiresAdvancingFont) = parent;
        _activeForms.Remove(form.Reference);
    }

    private void ShowString(NativePdfValueRange range)
    {
        if (_state.Font is not { } selected) throw NativePdfStructure.Invalid();
        if (!inspectOcrText)
        {
            bool invisible = _state.RenderingMode == 3;
            if (selected.IsOcrLayerFont)
            {
                if (!invisible || _actualText is null || _state.Points != 1 || _state.HorizontalScale != 1 ||
                    _state.Rise != 0 || _state.CharacterSpacing != 0 || _state.WordSpacing != 0)
                    throw NativePdfStructure.Invalid();
            }
            else if (invisible && (_actualText is null || selected.UsesTextAdvances))
                throw NativePdfStructure.Invalid();
        }
        ReadOnlySpan<byte> raw = _content.AsSpan(range.Start, range.End - range.Start);
        byte[]? rented = null;
        Span<byte> characters = raw.Length <= 256 ? stackalloc byte[256] :
            (rented = ArrayPool<byte>.Shared.Rent(raw.Length));
        try
        {
            int count = NativePdfStringBytes.Decode(raw, characters);
            if (inspectOcrText || selected.UsesTextAdvances)
            {
                ReadOnlySpan<byte> remaining = characters[..count];
                while (!remaining.IsEmpty)
                {
                    budget.Read();
                    var code = selected.ReadCode(remaining, budget);
                    string text = selected.Unicode.Find(code) ??
                        (_actualText is not null ? "\uFFFD" : throw NativePdfStructure.Invalid());
                    if (inspectOcrText) ObserveOcrText(text);
                    else ShowAdvancing(selected, code, text);
                    remaining = remaining[code.Length..];
                }
            }
            else
            {
                if (count != 2 || !_positioned) throw NativePdfStructure.Invalid();
                ShowPositioned(selected, BinaryPrimitives.ReadUInt16BigEndian(characters[..count]));
            }
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    private void ObserveOcrText(string text)
    {
        if (_actualText is null) _ocrTextPresent |= !string.IsNullOrWhiteSpace(text);
        else if (!_actualGlyphSeen)
        {
            _actualGlyphSeen = true;
            _ocrTextPresent |= _actualText.Any(letter => letter != '\u00ad' && !char.IsWhiteSpace(letter));
        }
    }

    private void ShowAdvancing(NativePdfTextFont font, NativePdfCharacterCode code, string text)
    {
        var basis = _textMatrix.Then(_transform);
        var placed = new NativePdfTextMatrix(_state.HorizontalScale, 0, 0, 1, 0, _state.Rise).Then(basis);
        var simple = font.Simple;
        var cid = font.Cid;
        ushort selector = cid?.Encoding.Resolve(code) ?? (ushort)code.Value;
        var vertical = font.IsVertical ? cid!.VerticalMetrics(selector) : (NativePdfVerticalMetrics?)null;
        double displacement = (vertical?.AdvanceY ?? simple?.Width((byte)selector) ?? cid!.Width(selector)) * _state.Points / 1000;
        double size = font.IsOcrLayerFont ? OcrPointSize(basis) : basis.AdvancingPointSize(_state.Points);
        if (_glyphs is not null)
        {
            NativePdfTextGlyph? glyph;
            if (font.IsOcrLayerFont)
                glyph = new(text, placed.Point(0, 0), placed.Point(displacement, 0), size,
                    NativePdfTextMatrix.Enclose(placed.Point(0, -.2), placed.Point(displacement, -.2),
                        placed.Point(displacement, .8), placed.Point(0, .8)));
            else if (vertical is { } metrics)
                glyph = cid!.Geometry?.PlaceVertical(selector, text, metrics, displacement, _state.Points, size, placed);
            else
                glyph = simple is not null ? simple.Place((byte)selector, text, displacement, _state.Points, size, placed)
                    : cid!.Geometry?.Place(selector, text, displacement, _state.Points, size, placed);
            if (glyph is not { } positioned) throw NativePdfStructure.Invalid();
            RecordSearchGlyph(positioned);
        }
        else
        {
            var end = vertical.HasValue ? placed.Point(0, displacement) : placed.Point(displacement, 0);
            var positioned = new NativePdfTextGlyph(text, placed.Point(0, 0), end, size, null)
            {
                IsVertical = vertical.HasValue
            };
            _hasRotatedAdvances |= positioned.IsVertical || positioned.IsRotated;
            if (ApplyReplacement(positioned) is { } visible)
            {
                _rotatedText!.Add(visible);
                if (_rotatedText.Length > MaximumCharacters) throw NativePdfStructure.Invalid();
                if (!_hasHorizontalCopyText && visible.Value.Length != 0)
                {
                    if (visible.IsVertical) (_verticalCopyGlyphs ??= []).Add(visible);
                    else if (!string.IsNullOrWhiteSpace(visible.Value))
                    {
                        _hasHorizontalCopyText = true;
                        _verticalCopyGlyphs = null;
                    }
                }
                if (!_hasRotatedAdvances) _advancingText?.Add(visible, MaximumCharacters);
            }
            // Empty ActualText continuations still advance the horizontal copy-text cursor.
            else if (font.IsOcrLayerFont && !_hasRotatedAdvances)
                _advancingText?.Add(positioned with { Value = string.Empty }, MaximumCharacters);
        }
        double spacing = _state.CharacterSpacing + (code is { Length: 1, Value: 32 } ? _state.WordSpacing : 0);
        Advance(displacement + spacing);
    }

    private double OcrPointSize(NativePdfTextMatrix basis)
    {
        if (!(basis.A == 0 && basis.D == 0 || basis.B == 0 && basis.C == 0) ||
            basis.A * basis.D - basis.B * basis.C <= 0) throw NativePdfStructure.Invalid();
        // For orthogonal OCR runs, the compatibility reader measures size on the displayed vertical axis.
        double vertical = pageRotation is 90 or 270 ? Math.Max(Math.Abs(basis.A), Math.Abs(basis.C)) :
            Math.Max(Math.Abs(basis.B), Math.Abs(basis.D));
        double points = Math.Round(vertical, 2);
        return points is > 0 and <= 1_000_000 ? points : throw NativePdfStructure.Invalid();
    }

    private void ShowPositioned(NativePdfTextFont font, ushort character)
    {
        string literal = font.Unicode.Translate(new(character, 2));
        // One new absolute Tm precedes every native Tj, so advance widths are never inferred.
        _positioned = false;
        if (recordReplayLayout)
        {
            _actualGlyphSeen = true;
            StorePositionedGlyph(font.Geometry!.PlaceForReplay(character, literal, _state.Points, _state.Rise, _textMatrix, _transform));
            return;
        }
        var placed = _textMatrix.Then(_transform);
        if (_glyphs is not null)
        {
            var physical = new NativePdfTextMatrix(1, 0, 0, 1, 0, _state.Rise).Then(placed);
            bool joinControl = IsJoinControl(literal);
            var glyph = font.Geometry!.Place(character, literal, _state.Points, physical,
                allowEmptyInk: joinControl || _actualText is not null && _actualGlyphSeen && literal == "\uFEFF");
            if (joinControl && glyph.Ink is null)
                glyph = glyph with { End = glyph.Start };
            if (_state.Rise != 0)
            {
                var offset = physical.Point(0, 0);
                var origin = placed.Point(0, 0);
                glyph = glyph with
                {
                    Start = origin,
                    End = new(glyph.End.X - offset.X + origin.X, glyph.End.Y - offset.Y + origin.Y)
                };
            }
            RecordSearchGlyph(glyph, positioned: true);
            return;
        }
        var position = GetBaseline(placed);
        if (_actualText is null)
            Append(literal, position);
        else
        {
            _firstMarkedGlyph ??= position;
            _lastMarkedGlyph = position;
            _actualGlyphSeen = true;
        }
    }

    private void RecordSearchGlyph(NativePdfTextGlyph glyph, bool positioned = false)
    {
        var activeClip = clip!;
        var ink = activeClip.VisibleInk(glyph, positioned, shapedCluster: positioned && _actualText is not null);
        bool hidden = activeClip.Mode == NativePdfTextClipMode.Selection &&
            (glyph.Ink is not null && ink is null || _state.RenderingMode == 0 && !_state.FillVisible);
        glyph = glyph with { Ink = ink };
        var replacement = ApplyReplacement(glyph);
        if (hidden) return;
        if (replacement is not { } visible)
        {
            if (_positionedActualTextCluster is { } cluster)
                AccumulatePositionedCluster(cluster, glyph, positioned);
            return;
        }
        if (_actualText is not null)
        {
            if (visible.Ink is null && !string.IsNullOrWhiteSpace(visible.Value) &&
                !(positioned && IsJoinControl(glyph.Value) && visible.Value == glyph.Value))
                throw NativePdfStructure.Invalid();
            if (positioned && glyph.Value == _actualText && !glyph.IsRotated && glyph.Ink is not null)
                _positionedActualTextCluster = glyph;
        }
        StorePositionedGlyph(visible);
    }

    private static bool IsJoinControl(string value) => value is "\u200C" or "\u200D";

    private void AccumulatePositionedCluster(NativePdfTextGlyph cluster, NativePdfTextGlyph glyph, bool positioned)
    {
        // The writer maps a shaped cluster on its first glyph and reserves U+FEFF for continuations.
        // Other uses of ActualText retain the existing first-glyph geometry.
        if (!positioned || glyph.Value != "\uFEFF" || glyph.IsRotated || glyph.Start.Y != cluster.Start.Y ||
            glyph.FontResourceOffset != cluster.FontResourceOffset || glyph.PointSize != cluster.PointSize)
        {
            _positionedActualTextCluster = null;
            return;
        }
        if (glyph.Ink is not { } ink || cluster.Ink is not { } total) return;
        _positionedActualTextCluster = cluster with
        {
            Start = new(Math.Min(cluster.Start.X, glyph.Start.X), cluster.Start.Y),
            End = new(Math.Max(cluster.End.X, glyph.End.X), cluster.End.Y),
            Ink = new(Math.Min(total.Left, ink.Left), Math.Min(total.Bottom, ink.Bottom),
                Math.Max(total.Right, ink.Right), Math.Max(total.Top, ink.Top))
        };
    }

    private void StorePositionedGlyph(NativePdfTextGlyph glyph)
    {
        _searchCharacters += glyph.Value.Length;
        var glyphs = _glyphs!;
        if (clip?.Mode == NativePdfTextClipMode.Selection &&
            (_searchCharacters > MaximumCharacters || glyphs.Count >= MaximumSelectionGlyphs))
            throw new InvalidDataException("此 PDF 页面的字形数量或文字量超过选择预算。");
        if (_searchCharacters > MaximumCharacters || glyphs.Count >= MaximumCharacters) throw NativePdfStructure.Invalid();
        glyphs.Add(glyph);
    }

    private NativePdfTextGlyph? ApplyReplacement(NativePdfTextGlyph glyph)
    {
        if (_actualText is null) return glyph;
        if (_actualGlyphSeen) return null;
        _actualGlyphSeen = true;
        string replacement = _actualText.Replace("\u00ad", string.Empty);
        return replacement.Length == 0 ? null : glyph with { Value = replacement };
    }

    private void MoveLine(double x, double y) =>
        _textMatrix = _lineMatrix = new NativePdfTextMatrix(1, 0, 0, 1, x, y).Then(_lineMatrix);

    private void Advance(double displacement)
    {
        bool vertical = _state.Font?.IsVertical == true;
        double x = vertical ? 0 : displacement * _state.HorizontalScale;
        double y = vertical ? displacement : 0;
        _textMatrix = new NativePdfTextMatrix(1, 0, 0, 1, x, y).Then(_textMatrix);
        _ = _textMatrix.Point(0, 0);
    }

    private void RequireAdvancingText(int count)
    {
        RequireText();
        RequireAdvancingState(count);
    }

    private void RequireAdvancingState(int count)
    {
        RequireCount(count);
        if (_usesAdvancingFont is false) throw NativePdfStructure.Invalid();
        _requiresAdvancingFont = true;
    }

    private static NativePdfValueRange ReadRawValue(ref NativePdfStructureCursor stream)
    {
        _ = stream.Next;
        int start = stream.Position;
        stream.SkipValue();
        return new(start, stream.Position);
    }

    private void TrackPath(NativePdfTextClip active, string operation)
    {
        if (recordPageEvidence)
        {
            switch (operation)
            {
                case "m":
                    _hasSubpath = true;
                    break;
                case "re":
                    _hasSubpath = _pathHasSegments = true;
                    break;
                case "l":
                case "c":
                case "v":
                case "y":
                    if (!_hasSubpath) throw NativePdfStructure.Invalid();
                    _pathHasSegments = true;
                    break;
                case "h":
                    if (!_hasSubpath) throw NativePdfStructure.Invalid();
                    break;
                case "n" when !_hasSubpath:
                    break;
                case "n":
                case "s":
                case "S":
                case "F":
                case "f":
                case "f*":
                case "B":
                case "B*":
                case "b":
                case "b*":
                    if (!_pathHasSegments) throw NativePdfStructure.Invalid();
                    PathCount++;
                    _hasSubpath = _pathHasSegments = false;
                    break;
            }
        }
        if (active.Mode == NativePdfTextClipMode.Ignore) return;
        switch (operation)
        {
            case "m":
            case "l":
                active.Point(_transform.Point(Number(0), Number(1)), move: operation == "m");
                break;
            case "re":
                double x = Number(0), y = Number(1), right = x + Number(2), top = y + Number(3);
                active.Rectangle(_transform.Point(x, y), _transform.Point(right, y), _transform.Point(right, top), _transform.Point(x, top));
                break;
            case "c":
            case "v":
            case "y":
                active.Curve();
                break;
            case "h":
                active.Close();
                break;
            case "W":
            case "W*":
                active.BeginClip();
                break;
            case "n":
            case "s":
            case "S":
            case "F":
            case "f":
            case "f*":
            case "B":
            case "B*":
            case "b":
            case "b*":
                active.EndPath();
                break;
        }
    }

    private void Append(string value, Baseline position)
    {
        bool newLine = _line is not { } previous || !SameLine(previous, position);
        bool newlineNeeded = newLine && _text.Length > 0 && _text[^1] is not ('\r' or '\n');
        if (value.Length > MaximumCharacters - _text.Length - (newlineNeeded ? 1 : 0)) throw NativePdfStructure.Invalid();
        if (newlineNeeded) _text.Append('\n');
        if (newLine) _line = position;
        _text.Append(value);
    }

    private static bool SameLine(Baseline first, Baseline second) =>
        first.DirX * second.DirX + first.DirY * second.DirY >= .999 &&
        Math.Abs(first.DirX * (second.Y - first.Y) - first.DirY * (second.X - first.X)) <= .75;

    private void BeginMarkedContent(bool hasProperties)
    {
        RequireCount(hasProperties ? 2 : 1);
        string tag = Name(0);
        if (tag is "" or "OC" || ++_markedDepth > MaximumMarkedDepth) throw NativePdfStructure.Invalid();
        if (!hasProperties) return;

        var operand = _arguments[1];
        ReadOnlySpan<byte> dictionary = operand.Kind switch
        {
            OperandKind.Dictionary => _content.AsSpan(operand.Range.Start, operand.Range.End - operand.Range.Start),
            OperandKind.Name => _resources.MarkedProperties(operand.Text!).Span,
            _ => throw NativePdfStructure.Invalid()
        };
        var properties = new NativePdfStructureCursor(dictionary, 0, dictionary.Length, budget);
        foreach (var (name, field) in properties.ReadDictionary())
        {
            var value = new NativePdfStructureCursor(dictionary, field.Start, field.End, budget);
            switch (name)
            {
                case "MCID" when tag != "Artifact":
                    _ = value.ReadUnsigned();
                    if (!value.AtEnd) throw NativePdfStructure.Invalid();
                    break;
                case "Type" or "Subtype" when tag == "Artifact":
                    _ = value.ReadName();
                    if (!value.AtEnd) throw NativePdfStructure.Invalid();
                    break;
                case "ActualText" when inspectOcrText || tag == "Span" && clip?.Mode != NativePdfTextClipMode.Layout:
                    _actualText = ReadActualText(dictionary[field.Start..field.End]);
                    _actualGlyphSeen = false;
                    _firstMarkedGlyph = _lastMarkedGlyph = null;
                    break;
                default:
                    throw NativePdfStructure.Invalid();
            }
        }
        if (!properties.AtEnd) throw NativePdfStructure.Invalid();
    }

    private void EndMarkedContent(int markedBase)
    {
        if (_markedDepth <= markedBase) throw NativePdfStructure.Invalid();
        _markedDepth--;
        if (_actualText is null) return;
        if (inspectOcrText)
        {
            _actualText = null;
            _actualGlyphSeen = false;
            return;
        }
        if (!_actualGlyphSeen) throw NativePdfStructure.Invalid();
        if (_positionedActualTextCluster is { } cluster && _glyphs is { Count: > 0 })
            _glyphs[^1] = cluster with { Value = _glyphs[^1].Value };
        _positionedActualTextCluster = null;
        if (_firstMarkedGlyph is { } start && _lastMarkedGlyph is { } last && _actualText.Length > 0)
        {
            Append(_actualText, start);
            if (!SameLine(start, last)) _line = last;
        }
        _actualText = null;
    }

    private static string ReadActualText(ReadOnlySpan<byte> raw)
    {
        if (raw.Length > 256 * 1024) throw NativePdfStructure.Invalid();
        byte[] data = ArrayPool<byte>.Shared.Rent(raw.Length);
        try
        {
            int length = NativePdfStringBytes.Decode(raw, data);
            var text = data.AsSpan(0, length);
            if (text.Length >= 2 && text[0] == 0xfe && text[1] == 0xff) return NativePdfUnicodeMap.Decode(text[2..]);
            foreach (byte item in text)
                if (item is not (9 or 10 or 13 or >= 32 and <= 126)) throw NativePdfStructure.Invalid();
            return Encoding.ASCII.GetString(text);
        }
        finally { ArrayPool<byte>.Shared.Return(data, clearArray: true); }
    }

    private void Push(Operand value)
    {
        if (_arguments.Count == 6) throw NativePdfStructure.Invalid();
        _arguments.Add(value);
    }

    private void RequireCount(int count)
    {
        if (_arguments.Count != count) throw NativePdfStructure.Invalid();
    }

    private void RequireText()
    {
        if (!_inText) throw NativePdfStructure.Invalid();
    }

    private void RequireOutsideText()
    {
        if (_inText) throw NativePdfStructure.Invalid();
    }

    private Operand Argument(int index, OperandKind expected)
    {
        var value = _arguments[index];
        return value.Kind == expected ? value : throw NativePdfStructure.Invalid();
    }

    private string Name(int index) => Argument(index, OperandKind.Name).Text!;
    private double Number(int index) => Argument(index, OperandKind.Number).Number;

    private NativePdfTextMatrix Matrix()
    {
        RequireCount(6);
        return new(Number(0), Number(1), Number(2), Number(3), Number(4), Number(5));
    }

    private enum OperandKind { Number, Name, String, Array, Dictionary }
    private readonly record struct Operand(OperandKind Kind, double Number = 0, string? Text = null, NativePdfValueRange Range = default);
    private readonly record struct TextState(NativePdfTextFont? Font, double Points, double HorizontalScale, double CharacterSpacing,
        double WordSpacing, double Leading, double Rise, int RenderingMode = 0, bool FillVisible = true,
        bool FillSpot = false, bool StrokeSpot = false);
    private readonly record struct Baseline(double X, double Y, double DirX, double DirY);

    private static Baseline GetBaseline(NativePdfTextMatrix matrix)
    {
        double scale = Math.Sqrt(matrix.A * matrix.A + matrix.B * matrix.B);
        if (!double.IsFinite(scale) || scale <= 0) throw NativePdfStructure.Invalid();
        var point = matrix.Point(0, 0);
        return new(point.X, point.Y, matrix.A / scale, matrix.B / scale);
    }
}
