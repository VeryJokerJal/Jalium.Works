using System.Collections.Immutable;
using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static string FieldKey(Guid paragraph, int index) => $"field:{paragraph:N}:{index}";

    private enum WordInlineEvent { Leaf, SimpleBegin, SimpleEnd, HiddenRevision, MoveBoundary, GuideBegin, GuideEnd }

    private static IEnumerable<(XElement Element, WordInlineEvent Event)> WordInlines(XElement container, XNamespace ns, bool revisions = false)
    {
        var scopes = new Stack<(IEnumerator<XElement> Children, XElement? Simple)>();
        scopes.Push((container.Elements().GetEnumerator(), null));
        try
        {
            while (scopes.TryPeek(out var scope))
            {
                if (!scope.Children.MoveNext())
                {
                    scopes.Pop();
                    scope.Children.Dispose();
                    if (scope.Simple is { } closing) yield return (closing, WordInlineEvent.SimpleEnd);
                    continue;
                }
                var child = scope.Children.Current;
                if (revisions && FigureChoice(child) is { } drawing)
                {
                    yield return (drawing, WordInlineEvent.Leaf);
                    continue;
                }
                if (revisions && IsMathObject(child))
                {
                    yield return (child, WordInlineEvent.Leaf);
                    continue;
                }
                if (child.Name.Namespace != ns || child.Name.LocalName == "pPr") continue;
                if (child.Name.LocalName is "del" or "moveFrom")
                {
                    if (revisions) yield return (child, WordInlineEvent.HiddenRevision);
                    continue;
                }
                if (child.Name.LocalName is "moveToRangeStart" or "moveToRangeEnd" or "moveFromRangeStart" or "moveFromRangeEnd")
                {
                    if (revisions) yield return (child, WordInlineEvent.MoveBoundary);
                    continue;
                }
                if (revisions && TryWordCitationControl(child, out _))
                {
                    scopes.Push((child.Element(ns + "sdtContent")!.Elements().GetEnumerator(), null));
                    continue;
                }
                if (child.Name.LocalName is "r" or "bookmarkStart" or "bookmarkEnd" or "commentRangeStart" or "commentRangeEnd" or "permStart" or "permEnd" ||
                    revisions && child.Name.LocalName == "sdt")
                {
                    yield return (child, WordInlineEvent.Leaf);
                    continue;
                }
                if (child.Name.LocalName == "fldSimple")
                {
                    yield return (child, WordInlineEvent.SimpleBegin);
                    scopes.Push((child.Elements().GetEnumerator(), child));
                }
                else if (child.HasElements) scopes.Push((child.Elements().GetEnumerator(), null));
            }
        }
        finally
        {
            while (scopes.TryPop(out var scope)) scope.Children.Dispose();
        }
    }

    private sealed class WordFieldReader(Func<int> visibleOffset, Func<int, Guid> identity, Action reportLoss)
    {
        private readonly Stack<Frame> _frames = new();
        private readonly List<TextField> _fields = [];
        private int _count, _ignoredDepth;
        private bool _loss;

        internal bool IsVisible => !_frames.TryPeek(out var current) || current.Separated && current.Hidden is null;

        internal bool IsContentsEntryInstruction
        {
            get
            {
                if (_ignoredDepth != 0 || _frames.Count != 1 || !_frames.TryPeek(out var current) || current.Separated) return false;
                var instruction = current.Code.ToString().AsSpan().TrimStart();
                return instruction.Length >= 2 && instruction[..2].Equals("TC", StringComparison.OrdinalIgnoreCase) &&
                    (instruction.Length == 2 || char.IsWhiteSpace(instruction[2]));
            }
        }

        internal void Begin(XElement element, bool simple)
        {
            if (_ignoredDepth > 0 || _frames.Count >= TextFields.MaximumDepth || _count >= TextFields.MaximumPerParagraph)
            {
                _ignoredDepth++;
                Loss();
                return;
            }
            _frames.TryPeek(out var parent);
            bool argument = parent is { Separated: false };
            var hidden = argument ? new StringBuilder() : parent?.Hidden;
            string code = simple ? Attr(element, "instr") ?? "" : "";
            if (code.Length > TextFields.MaximumCodeLength)
            {
                _ignoredDepth++;
                Loss();
                return;
            }
            _frames.Push(new Frame(identity(_count++), hidden?.Length ?? visibleOffset(),
                simple, IsTrue(Attr(element, "fldLock")), IsTrue(Attr(element, "dirty")), hidden, argument)
            {
                Code = new(code),
                Separated = simple
            });
        }

        internal void Marker(XElement element)
        {
            switch (Attr(element, "fldCharType"))
            {
                case "begin": Begin(element, false); break;
                case "separate" when _ignoredDepth == 0:
                    if (_frames.TryPeek(out var frame) && !frame.Separated) frame.Separated = true;
                    else Loss();
                    break;
                case "separate": break;
                case "end": End(false); break;
                default: Loss(); break;
            }
        }

        internal void Code(string text)
        {
            if (_ignoredDepth > 0) return;
            if (!_frames.TryPeek(out var frame) || frame.Separated)
            {
                Loss();
                return;
            }
            if (text.Length <= TextFields.MaximumCodeLength - frame.Code.Length) frame.Code.Append(text);
            else { frame.Invalid = true; Loss(); }
        }

        internal bool Cache(string text)
        {
            if (!_frames.TryPeek(out var frame)) return true;
            if (!frame.Separated) { Loss(); return false; }
            if (frame.Hidden is not { } hidden) return true;
            if (text.Length <= TextFields.MaximumCodeLength - hidden.Length) hidden.Append(text);
            else { frame.Invalid = true; Loss(); }
            return false;
        }

        internal void End(bool simple)
        {
            if (_ignoredDepth > 0) { _ignoredDepth--; return; }
            if (!_frames.TryPeek(out var field) || field.Simple != simple)
            {
                Loss();
                return;
            }
            _frames.Pop();
            if (field.Invalid || field.Hidden is { Length: > TextFields.MaximumCodeLength })
            {
                if (_frames.TryPeek(out var containing)) containing.Invalid = true;
                return;
            }
            int end = field.Hidden?.Length ?? visibleOffset();
            var definition = new TextFieldDefinition(field.Code.ToString(), field.Locked, field.Dirty, field.Separated)
            {
                Arguments = [.. field.Arguments]
            };
            var model = new TextField(field.Id, field.Start, end - field.Start, definition) { ResultFields = [.. field.Results] };
            if (_frames.TryPeek(out var parent))
            {
                if (field.Argument) parent.Arguments.Add(new(parent.Code.Length, model, field.Hidden!.ToString()));
                else parent.Results.Add(model);
            }
            else _fields.Add(model);
        }

        internal ImmutableArray<TextField> Complete()
        {
            if (_frames.Count > 0 || _ignoredDepth > 0) Loss();
            return [.. _fields];
        }

        internal void Loss()
        {
            if (_loss) return;
            _loss = true;
            reportLoss();
        }

        private static bool IsTrue(string? text) => text is "1" or "true" or "on";

        private sealed class Frame(Guid id, int start, bool simple, bool locked, bool dirty, StringBuilder? hidden, bool argument)
        {
            internal Guid Id { get; } = id;
            internal int Start { get; } = start;
            internal bool Simple { get; } = simple;
            internal bool Locked { get; } = locked;
            internal bool Dirty { get; } = dirty;
            internal StringBuilder? Hidden { get; } = hidden;
            internal bool Argument { get; } = argument;
            internal StringBuilder Code = new();
            internal bool Separated, Invalid;
            internal List<TextFieldArgument> Arguments { get; } = [];
            internal List<TextField> Results { get; } = [];
        }
    }

    private sealed class WordFieldWriter(Action<string, Guid> identity, Guid paragraph, ImmutableArray<TextField> fields)
    {
        private readonly Dictionary<int, List<XElement>> _markers = [];
        private int _index;

        internal void Prepare()
        {
            foreach (var field in fields) AddField(field, (offset, node) =>
            {
                if (!_markers.TryGetValue(offset, out var nodes)) _markers.Add(offset, nodes = []);
                nodes.Add(node);
            });
        }

        internal void Append(XElement owner, int offset, Action? atBoundary = null)
        {
            if (!_markers.Remove(offset, out var nodes)) { atBoundary?.Invoke(); return; }
            if (atBoundary is null) { owner.Add(nodes); return; }
            int precedingEnds = nodes.TakeWhile(node => Attr(Child(node, "fldChar"), "fldCharType") == "end").Count();
            owner.Add(nodes.Take(precedingEnds));
            atBoundary();
            owner.Add(nodes.Skip(precedingEnds));
        }

        private void AddField(TextField field, Action<int, XElement> emit, string? hidden = null)
        {
            identity(FieldKey(paragraph, _index++), field.Id);
            var definition = field.Definition;
            int start = field.Start, end = start + field.Length;
            // XE and TA are resultless fields. Explicit hidden text formatting can exclude them from Word's directory calculation.
            emit(start, NativeMarker("begin", definition));
            int codeOffset = 0;
            foreach (var argument in definition.Arguments)
            {
                WriteCode(codeOffset, argument.CodeOffset);
                AddField(argument.Field, (_, node) => emit(start, node), argument.CachedResult);
                codeOffset = argument.CodeOffset;
            }
            WriteCode(codeOffset, definition.Code.Length);
            if (definition.HasResult)
            {
                emit(start, NativeMarker("separate"));
                if (hidden is null)
                {
                    foreach (var nested in field.ResultFields) AddField(nested, emit);
                }
                else
                {
                    int offset = start;
                    foreach (var nested in field.ResultFields)
                    {
                        if (offset < nested.Start) emit(start, WriteRun(new TextRun(hidden[offset..nested.Start])));
                        AddField(nested, (_, node) => emit(start, node), hidden);
                        offset = nested.Start + nested.Length;
                    }
                    if (offset < end) emit(start, WriteRun(new TextRun(hidden[offset..end])));
                }
            }
            emit(end, NativeMarker("end"));

            void WriteCode(int from, int to)
            {
                if (from < to) emit(start, new XElement(W + "r", Literal(W + "instrText", definition.Code[from..to])));
            }
        }

        internal static XElement NativeMarker(string type, TextFieldDefinition? definition = null) => new(W + "r",
            new XElement(W + "fldChar", new XAttribute(W + "fldCharType", type),
                definition?.Locked == true ? new XAttribute(W + "fldLock", "1") : null,
                definition?.Dirty == true ? new XAttribute(W + "dirty", "1") : null));
    }
}
