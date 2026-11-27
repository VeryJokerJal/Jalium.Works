using System.Collections.Immutable;
using System.Text;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using ModelPdf = Jalium.Works.Engine.PdfDocument;
using PdfFile = PdfSharp.Pdf.PdfDocument;
using static Jalium.Works.Pdf.PdfEditableFile;

namespace Jalium.Works.Pdf;

internal sealed class PdfFormFile
{
    private const int MaximumFields = 2048;
    private const int MaximumWidgets = 8192;
    internal const int MaximumValueSize = 4096;
    internal const int ReadOnly = 1, Required = 2, Multiline = 1 << 12;
    private const int Password = 1 << 13, NoToggleToOff = 1 << 14, Radio = 1 << 15, PushButton = 1 << 16;
    internal const int Combo = 1 << 17, EditableChoice = 1 << 18, MultiSelect = 1 << 21;
    private const int FileSelect = 1 << 20, Comb = 1 << 24, RichTextOrRadiosInUnison = 1 << 25;

    private readonly PdfFile _file;
    private readonly CancellationToken _token;
    private readonly PdfDictionary? _form;
    private readonly List<Entry> _fields = [];
    private readonly List<string> _notices = [];
    private readonly HashSet<PdfDictionary> _seen = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<PdfDictionary, PdfFormWidget> _locations = new(ReferenceEqualityComparer.Instance);
    private ImmutableArray<(Entry Field, PdfFormRule Calculation)> _calculationOrder = [];
    private string? _block;
    private int _fieldBudget = MaximumFields, _widgetBudget = MaximumWidgets;
    private bool _hasXfa, _hasSignatures;

    private PdfFormFile(PdfFile file, CancellationToken token)
    {
        _file = file;
        _token = token;
        _form = Dict(file.Internals.Catalog.Elements["/AcroForm"]);
        if (_form is null) return;
        _hasXfa = _form.Elements.ContainsKey("/XFA");
        _hasSignatures = ContainsSignatures(file, token);
        if (_hasSignatures) Block("此 PDF 含签名或认证权限，表单可供查看。");
        if (_hasXfa) Block("此 PDF 含 XFA 表单。当前支持显示原有 AcroForm 字段，XFA 填写与同步不可用。");
        if (Direct(_form.Elements["/Fields"]) is PdfArray roots)
        {
            foreach (var item in roots.Elements)
                if (Dict(item) is { } root) ReadField(root, "", new(), 0);
            FindWidgets();
            foreach (var group in _fields.GroupBy(field => field.Name, StringComparer.Ordinal).Where(group => group.Count() > 1))
                foreach (var field in group) field.Restriction ??= "字段名称重复，无法唯一定位。";
            ReadCalculationOrder();
            if (_fields.Any(field => field.HasUnrecognizedActions))
                _notices.Add("部分字段依赖此版本无法识别的表单动作，相关字段只供查看。");
        }
    }

    internal static Task<PdfFormReport> ReadAsync(ModelPdf source, CancellationToken token) => Task.Run(() =>
    {
        using var input = Input(source);
        using var file = Open(input, PdfDocumentOpenMode.Import);
        var form = new PdfFormFile(file, token);
        return form.Report();
    }, token);

    internal static Task<ModelPdf> FillAsync(ModelPdf source, ImmutableArray<PdfFormEdit> edits, CancellationToken token) => Task.Run(() =>
    {
        if (edits.IsDefaultOrEmpty || edits.Length > MaximumFields)
            throw new ArgumentException("请提供受预算约束的表单字段修改。", nameof(edits));
        using var input = Input(source);
        using var file = Open(input, PdfDocumentOpenMode.Modify);
        return new PdfFormFile(file, token).Fill(edits);
    }, token);

    private PdfFormReport Report() => new([.. _fields.Select(entry => entry.Describe(_block, _locations))],
        _hasXfa, _hasSignatures, [.. _notices]);

    private void Block(string cause)
    {
        _block ??= cause;
        _notices.Add(cause);
    }

    private void ReadField(PdfDictionary field, string parentName, Inherited inherited, int depth)
    {
        _token.ThrowIfCancellationRequested();
        if (depth > 32 || --_fieldBudget < 0)
            throw new InvalidDataException("PDF 表单超过字段数量或层级预算。");
        if (!_seen.Add(field)) throw new InvalidDataException("PDF 表单字段存在重复引用或循环。");

        var elements = field.Elements;
        var name = String(elements["/T"]);
        var fullName = name is { Length: > 0 } ? (parentName.Length == 0 ? name : parentName + "." + name) : parentName;
        if (fullName.Length > 1024) throw new InvalidDataException("PDF 表单字段名称超过长度预算。");
        inherited = new Inherited(Name(elements["/FT"]) ?? inherited.Kind, Integer(elements["/Ff"]) ?? inherited.Flags,
            Integer(elements["/MaxLen"]) ?? inherited.MaxLength, String(elements["/DA"]) ?? inherited.Appearance,
            Integer(elements["/Q"]) ?? inherited.Alignment, Direct(elements["/Opt"]) as PdfArray ?? inherited.Options,
            Direct(elements["/V"]) ?? inherited.Value);

        var children = ImmutableArray.CreateBuilder<PdfDictionary>();
        var widgets = ImmutableArray.CreateBuilder<PdfDictionary>();
        if (Name(elements["/Subtype"]) == "Widget") widgets.Add(field);
        if (Direct(elements["/Kids"]) is PdfArray kids)
        {
            foreach (var kid in kids.Elements)
            {
                _token.ThrowIfCancellationRequested();
                if (--_widgetBudget < 0) throw new InvalidDataException("PDF 表单控件超过数量预算。");
                if (Dict(kid) is not { } child) continue;
                if (Name(child.Elements["/Subtype"]) == "Widget" &&
                    !child.Elements.ContainsKey("/T") && !child.Elements.ContainsKey("/FT"))
                {
                    if (!_seen.Add(child)) throw new InvalidDataException("PDF 表单控件存在重复引用。");
                    widgets.Add(child);
                }
                else children.Add(child);
            }
        }
        if (children.Count != 0)
        {
            if (widgets.Count != 0) throw new InvalidDataException("父字段同时包含独立子字段及控件。");
            foreach (var child in children) ReadField(child, fullName, inherited, depth + 1);
            return;
        }

        var kind = inherited.Kind switch
        {
            "Tx" => PdfFormFieldKind.Text,
            "Ch" => PdfFormFieldKind.Choice,
            "Btn" when (inherited.Flags & PushButton) != 0 => PdfFormFieldKind.PushButton,
            "Btn" when (inherited.Flags & Radio) != 0 => PdfFormFieldKind.Radio,
            "Btn" => PdfFormFieldKind.CheckBox,
            "Sig" => PdfFormFieldKind.Signature,
            _ => PdfFormFieldKind.Unsupported
        };
        var entry = new Entry(field, fullName, String(elements["/TU"]) ?? (name ?? fullName), kind, widgets.ToImmutable(),
            inherited, String(_form?.Elements["/DA"]), Integer(_form?.Elements["/Q"]));
        _fields.Add(entry);
    }

    private void FindWidgets()
    {
        if (_fields.All(field => field.Widgets.IsEmpty)) return;
        var sought = _fields.SelectMany(field => field.Widgets).ToHashSet(ReferenceEqualityComparer.Instance);
        int budget = 100_000;
        for (int pageNumber = 1; pageNumber <= _file.PageCount; pageNumber++)
        {
            _token.ThrowIfCancellationRequested();
            var page = _file.Pages[pageNumber - 1];
            if (Direct(page.Elements["/Annots"]) is not PdfArray annots) continue;
            foreach (var item in annots.Elements)
            {
                if (--budget < 0) throw new InvalidDataException("PDF 页面控件超过扫描预算。");
                if (Dict(item) is not { } widget || !sought.Remove(widget) ||
                    PdfAnnotationFile.ReadBox(widget) is not { } rectangle) continue;
                var box = new PdfAnnotationGeometry(page).FromPdf(rectangle);
                _locations.Add(widget, new PdfFormWidget(pageNumber, box));
            }
            if (sought.Count == 0) break;
        }
    }

    private void ReadCalculationOrder()
    {
        if (_fields.All(field => !field.HasCalculation) && Direct(_form?.Elements["/CO"]) is not PdfArray { Elements.Count: > 0 })
            return;

        var completed = new HashSet<string>(_fields.Where(field => !field.HasCalculation && field.Kind == PdfFormFieldKind.Text &&
            !field.IsSensitive && !field.HasUnrecognizedActions).Select(field => field.Name), StringComparer.Ordinal);
        var order = ImmutableArray.CreateBuilder<(Entry Field, PdfFormRule Calculation)>();
        var byDict = _fields.ToDictionary<Entry, PdfDictionary>(field => field.Dictionary, ReferenceEqualityComparer.Instance);
        var uniqueNames = _fields.GroupBy(field => field.Name, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        if (Direct(_form?.Elements["/CO"]) is PdfArray items)
        {
            foreach (var item in items.Elements)
            {
                _token.ThrowIfCancellationRequested();
                if (Dict(item) is not { } dictionary || !byDict.TryGetValue(dictionary, out var entry) ||
                    entry.Calculation is not { } rule || entry.HasUnrecognizedActions || entry.Kind != PdfFormFieldKind.Text ||
                    entry.IsSensitive || !uniqueNames.Contains(entry.Name) || !completed.Add(entry.Name) ||
                    rule.Sources.Any(source => source == entry.Name || !completed.Contains(source) || !uniqueNames.Contains(source)))
                    break;
                order.Add((entry, rule));
            }
        }
        if (order.Count != _fields.Count(field => field.HasCalculation) ||
            Direct(_form?.Elements["/CO"]) is not PdfArray valid || valid.Elements.Count != order.Count)
        {
            Block("表单包含此版本无法可靠更新的计算规则，保留原有值与公式。");
            return;
        }
        _calculationOrder = order.ToImmutable();
    }

    private ModelPdf Fill(ImmutableArray<PdfFormEdit> edits)
    {
        if (_form is null) throw new InvalidOperationException("此 PDF 没有可填写的表单。");
        if (_block is { } blocked) throw new NotSupportedException(blocked);
        var values = _fields.GroupBy(field => field.Name, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        var changes = new Dictionary<Entry, ImmutableArray<string>>();
        foreach (var edit in edits)
        {
            _token.ThrowIfCancellationRequested();
            if (edit is null || string.IsNullOrEmpty(edit.Name) || edit.Values.IsDefault ||
                !values.TryGetValue(edit.Name, out var entry) || !changes.TryAdd(entry, edit.Values))
                throw new ArgumentException("表单填写请求包含未知、重复或无效字段。", nameof(edits));
            if (entry.Restriction is { } reason) throw new InvalidOperationException($"{entry.Name} · {reason}");
            entry.Validate(edit.Values);
        }

        foreach (var (entry, rule) in _calculationOrder)
        {
            _token.ThrowIfCancellationRequested();
            string value = rule.Evaluate(source =>
            {
                var field = values[source];
                var data = changes.GetValueOrDefault(field, field.Values);
                return data.IsEmpty ? "" : data[0];
            });
            var result = ImmutableArray.Create(value);
            entry.Validate(result);
            changes[entry] = result;
        }
        int remainingAppearance = PdfFormAppearance.MaximumTotalBytes;
        foreach (var (entry, replacement) in changes)
        {
            _token.ThrowIfCancellationRequested();
            entry.Write(_file, replacement, _token, ref remainingAppearance);
        }
        if (_fields.SelectMany(field => field.Widgets).All(widget => Dict(widget.Elements["/AP"])?.Elements["/N"] is not null))
            _form.Elements.SetBoolean("/NeedAppearances", false);
        return SaveCopy(_file, _token);
    }

    internal static PdfDictionary? Dict(PdfItem? item) => Direct(item) as PdfDictionary;
    internal static string? Name(PdfItem? item) => Direct(item) is PdfName name ? name.Value[1..] : null;
    internal static string? String(PdfItem? item) => Direct(item) switch
    {
        PdfString text => text.Value,
        PdfStringObject text => text.Value,
        _ => null
    };
    internal static int? Integer(PdfItem? item) => Direct(item) switch
    {
        PdfInteger number => number.Value,
        PdfIntegerObject number => number.Value,
        _ => null
    };

    private readonly record struct Inherited(string? Kind = null, int Flags = 0, int? MaxLength = null,
        string? Appearance = null, int? Alignment = null, PdfArray? Options = null, PdfItem? Value = null);

    private sealed class Entry
    {
        internal PdfDictionary Dictionary { get; }
        internal string Name { get; }
        internal string Label { get; }
        internal PdfFormFieldKind Kind { get; }
        internal string? Restriction;
        internal ImmutableArray<PdfDictionary> Widgets { get; }
        internal ImmutableArray<string> Values { get; }
        private readonly ImmutableArray<PdfFormChoice> _choices;
        private readonly ImmutableArray<WidgetStates> _buttonStates;
        private readonly int _flags, _alignment;
        private readonly int? _maxLength;
        private readonly string? _defaultAppearance;
        private readonly PdfFormRule? _validation;
        internal PdfFormRule? Calculation { get; }
        internal bool HasUnrecognizedActions { get; }
        internal bool HasCalculation { get; }
        internal bool IsSensitive { get; }
        private bool IsButton => Kind is PdfFormFieldKind.CheckBox or PdfFormFieldKind.Radio;
        private bool IsCombo => Kind == PdfFormFieldKind.Choice && (_flags & Combo) != 0;
        private bool IsRequired => (_flags & Required) != 0;
        private bool IsMultiline => Kind == PdfFormFieldKind.Text && (_flags & Multiline) != 0;
        private bool AllowsMultiple => Kind == PdfFormFieldKind.Choice && (_flags & MultiSelect) != 0 && !IsCombo;
        private bool AllowsCustom => IsCombo && (_flags & EditableChoice) != 0;

        internal Entry(PdfDictionary field, string name, string label, PdfFormFieldKind kind,
            ImmutableArray<PdfDictionary> widgets, Inherited inherited, string? defaultAppearance, int? alignment)
        {
            Dictionary = field;
            Name = name;
            Label = label.Length > 0 ? Trim(label) : name.Length > 0 ? name : "未命名字段";
            Kind = kind;
            Widgets = widgets;
            _flags = inherited.Flags;
            _maxLength = inherited.MaxLength is > 0 ? inherited.MaxLength : null;
            _defaultAppearance = inherited.Appearance ?? defaultAppearance;
            _alignment = inherited.Alignment ?? alignment ?? 0;
            IsSensitive = Kind == PdfFormFieldKind.Text && (_flags & (Password | FileSelect)) != 0;
            var actions = Dict(field.Elements["/AA"]);
            HasCalculation = actions?.Elements.ContainsKey("/C") == true;
            var jsValue = actions?.Elements["/V"];
            _validation = PdfFormRule.Validation(jsValue);
            Calculation = PdfFormRule.Calculation(actions?.Elements["/C"]);
            HasUnrecognizedActions = actions is not null && (actions.Elements.ContainsKey("/K") || actions.Elements.ContainsKey("/F") ||
                jsValue is not null && _validation is null || HasCalculation && Calculation is null);
            _buttonStates = IsButton ? [.. widgets.Select(WidgetStates.Read)] : [];
            _choices = IsButton ? [.. _buttonStates.SelectMany(widget => widget.On).Distinct(StringComparer.Ordinal)
                .Select(value => new PdfFormChoice(value, value))] : Kind == PdfFormFieldKind.Choice ? Choices(inherited.Options) : [];
            Values = IsSensitive || Kind is PdfFormFieldKind.PushButton or PdfFormFieldKind.Signature
                ? [] : ReadValues(inherited.Value);
            Restriction = name.Length == 0 ? "未命名字段无法定位。" : HasUnrecognizedActions ? "此字段需要未受支持的格式或验证动作。" :
                HasCalculation ? "此字段由表单计算。" : (_flags & ReadOnly) != 0 ? "字段为只读。" : kind switch
                {
                    PdfFormFieldKind.Text when IsSensitive || (_flags & (Comb | RichTextOrRadiosInUnison)) != 0 => "此文本字段格式不支持填写。",
                    PdfFormFieldKind.Signature or PdfFormFieldKind.PushButton or PdfFormFieldKind.Unsupported => "当前类型只供查看。",
                    PdfFormFieldKind.Radio when (_flags & RichTextOrRadiosInUnison) == 0 && _buttonStates.SelectMany(item => item.On)
                        .GroupBy(value => value, StringComparer.Ordinal).Any(group => group.Count() > 1) => "此单选组的外观状态无法区分。",
                    PdfFormFieldKind.Choice when _choices.IsEmpty && !AllowsCustom => "没有可用选项。",
                    _ => null
                };
            if (IsButton && (_choices.IsEmpty || _buttonStates.Any(widget => !widget.HasOff || widget.On.IsEmpty)))
                Restriction ??= "字段缺少明确的开关外观状态。";
            if (Kind == PdfFormFieldKind.Choice && inherited.Options is { } options && options.Elements.Count != _choices.Length)
                Restriction ??= "字段选项包含重复值或无法可靠映射的条目。";
            if (!IsButton && widgets.Any(widget => !PdfFormAppearance.Supports(widget)))
                Restriction ??= "字段小部件的尺寸或外观无法可靠更新。";
        }

        internal PdfFormField Describe(string? blocked, Dictionary<PdfDictionary, PdfFormWidget> pageLocations) =>
            new(Name, Label, Kind, Values, _choices, [.. Widgets.Where(pageLocations.ContainsKey).Select(widget => pageLocations[widget])],
                blocked is null && Restriction is null, IsRequired, IsMultiline, AllowsMultiple, AllowsCustom, _maxLength,
                blocked ?? Restriction);

        internal void Validate(ImmutableArray<string> replacement)
        {
            if (replacement.Length > MaximumFields || (!AllowsMultiple && replacement.Length > 1) ||
                replacement.Any(value => value is null || value.Length > MaximumValueSize ||
                    value.Any(ch => char.IsControl(ch) && (!IsMultiline || ch is not ('\r' or '\n' or '\t')))) ||
                replacement.Distinct(StringComparer.Ordinal).Count() != replacement.Length)
                throw new ArgumentException($"{Name} 的值不符合字段类型或长度限制。");
            if ((IsRequired || Kind == PdfFormFieldKind.Radio && (_flags & NoToggleToOff) != 0 && !Values.IsEmpty) &&
                (replacement.IsEmpty || (Kind == PdfFormFieldKind.Text && string.IsNullOrWhiteSpace(replacement[0]))))
                throw new ArgumentException($"{Name} 是必填字段。");
            if (_maxLength is { } maximum && replacement.Any(value => value.EnumerateRunes().Count() > maximum))
                throw new ArgumentException($"{Name} 最多输入 {maximum} 个字符。");
            if ((IsButton || Kind == PdfFormFieldKind.Choice && !AllowsCustom) &&
                replacement.Any(value => !_choices.Any(option => option.Value == value)))
                throw new ArgumentException($"{Name} 包含无效选项。");
            if (_validation is { } validation && !replacement.IsEmpty && !validation.Accepts(replacement[0]))
                throw new ArgumentException($"{Name} 的值超出表单要求的数值范围。");
        }

        internal void Write(PdfFile file, ImmutableArray<string> values, CancellationToken token, ref int remainingAppearance)
        {
            var fields = Dictionary.Elements;
            if (IsButton)
            {
                string state = values.IsEmpty ? "Off" : values[0];
                fields.SetName("/V", "/" + state);
                foreach (var widget in _buttonStates)
                    widget.Widget.Elements.SetName("/AS", widget.On.Contains(state) ? "/" + state : "/Off");
                return;
            }
            if (Kind == PdfFormFieldKind.Choice)
            {
                var indexByValue = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int i = 0; i < _choices.Length; i++) indexByValue.Add(_choices[i].Value, i);
                var indexes = values.Select(value => indexByValue.GetValueOrDefault(value, -1)).ToArray();
                if (AllowsMultiple)
                {
                    var sorted = indexes.Order().ToArray();
                    var selected = new PdfArray(file);
                    var indices = new PdfArray(file);
                    foreach (int i in sorted)
                    {
                        selected.Elements.Add(Unicode(_choices[i].Value));
                        indices.Elements.Add(new PdfInteger(i));
                    }
                    fields.SetValue("/V", selected);
                    fields.SetValue("/I", indices);
                }
                else if (values.IsEmpty)
                {
                    fields.SetValue("/V", PdfNull.Value);
                    fields.Remove("/I");
                }
                else
                {
                    fields.SetValue("/V", Unicode(values[0]));
                    fields.Remove("/I");
                }
                if (!IsCombo)
                    fields.SetInteger("/TI", indexes.Length == 0 ? 0 : indexes.Min());
                foreach (var widget in Widgets)
                    PdfFormAppearance.WriteChoice(file, widget, _defaultAppearance, _alignment, _choices, values, IsCombo, token, ref remainingAppearance);
            }
            else
            {
                string text = values.IsEmpty ? "" : values[0];
                fields.SetValue("/V", Unicode(text));
                foreach (var widget in Widgets)
                    PdfFormAppearance.WriteText(file, widget, _defaultAppearance, _alignment, text, IsMultiline, token, ref remainingAppearance);
            }
        }

        private static ImmutableArray<string> ReadValues(PdfItem? item) => item switch
        {
            PdfArray array => [.. array.Elements.Take(MaximumFields).Select(candidate => String(candidate) ?? PdfFormFile.Name(candidate))
                .OfType<string>().Select(Trim)],
            _ when PdfFormFile.Name(item) is { } value => value == "Off" ? [] : [Trim(value)],
            _ when String(item) is { Length: > 0 } text => [Trim(text)],
            _ => []
        };

        private static ImmutableArray<PdfFormChoice> Choices(PdfArray? options)
        {
            if (options is null) return [];
            if (options.Elements.Count > MaximumFields) throw new InvalidDataException("PDF 表单选项超出数量预算。");
            var result = ImmutableArray.CreateBuilder<PdfFormChoice>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in options.Elements)
            {
                var option = Direct(item);
                var value = String(option);
                var text = value;
                if (option is PdfArray { Elements.Count: 2 } pair)
                {
                    value = String(pair.Elements[0]);
                    text = String(pair.Elements[1]);
                }
                if (value is not null && text is not null && value.Length <= MaximumValueSize && seen.Add(value))
                    result.Add(new(value, Trim(text)));
            }
            return result.ToImmutable();
        }
    }

    private sealed record WidgetStates(PdfDictionary Widget, ImmutableArray<string> On, bool HasOff)
    {
        internal static WidgetStates Read(PdfDictionary widget)
        {
            var appearances = Dict(Dict(widget.Elements["/AP"])?.Elements["/N"]);
            if (appearances is null || appearances.Stream is not null) return new(widget, [], false);
            return new(widget, [.. appearances.Elements.Keys.Where(key => key != "/Off" && key.Length is > 1 and < 255 &&
                Dict(appearances.Elements[key])?.Stream is not null).Select(key => key[1..])],
                Dict(appearances.Elements["/Off"])?.Stream is not null);
        }
    }

    private static string Trim(string value) => value[..Math.Min(value.Length, MaximumValueSize)];
    private static PdfString Unicode(string value) => new(value, PdfStringEncoding.Unicode);
}
