using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Input;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

/// <summary>Template-driven local preview of a rich cell. It never resolves a provider or a URL.</summary>
[TemplatePart(Name = "PART_CardSurface", Type = typeof(FrameworkElement))]
[TemplatePart(Name = "PART_CloseCard", Type = typeof(WorkButton))]
[TemplatePart(Name = "PART_CardCancel", Type = typeof(WorkButton))]
[TemplatePart(Name = "PART_ConvertCard", Type = typeof(WorkButton))]
[TemplatePart(Name = "PART_CardScroll", Type = typeof(ScrollViewer))]
public sealed class CellDataCard : Control
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value),
        typeof(WorksheetRichValue), typeof(CellDataCard), new PropertyMetadata(null, (sender, _) => ((CellDataCard)sender).Update()));
    private static readonly DependencyPropertyKey StateKey = DependencyProperty.RegisterReadOnly(nameof(TemplateState),
        typeof(object), typeof(CellDataCard), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = StateKey.DependencyProperty;
    public object? TemplateState => GetValue(TemplateStateProperty);
    public WorksheetRichValue? Value { get => (WorksheetRichValue?)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public event EventHandler? CloseRequested;

    private readonly RasterImageStore _images = new();
    private FrameworkElement? _surface;
    private WorkButton? _close;
    private ScrollViewer? _scroll;
    private Actions? _actions;

    internal sealed record Actions(string Location, CellAddress? Destination, bool Creating, Action Close,
        Action<WorksheetValueField>? Insert, Action? Convert, Action? Save);

    static CellDataCard() => DefaultStyleKeyProperty.OverrideMetadata(typeof(CellDataCard),
        new FrameworkPropertyMetadata(typeof(CellDataCard)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CardState))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(CardField))]
    public CellDataCard()
    {
        Unloaded += (_, _) => Release();
        Loaded += (_, _) => { if (TemplateState is null) Update(); };
    }

    public override void OnApplyTemplate()
    {
        _surface?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _surface = GetTemplateChild("PART_CardSurface") as FrameworkElement;
        _close = GetTemplateChild("PART_CloseCard") as WorkButton;
        _scroll = GetTemplateChild("PART_CardScroll") as ScrollViewer;
        if (_surface is not null) _surface.DataContext = TemplateState;
    }

    internal void Present(WorksheetRichValue? value, Actions? actions)
    {
        _actions = actions;
        if (Value == value) Update();
        else Value = value;
    }

    internal void FocusClose() => _close?.Focus();

    private void FocusConversion(bool confirming)
    {
        if (GetTemplateChild(confirming ? "PART_CardCancel" : "PART_ConvertCard") is not WorkButton button ||
            !button.Focus()) FocusClose();
    }

    internal void Report(string message)
    {
        if (TemplateState is CardState state) state.Status = message;
    }

    internal void Dismiss()
    {
        if (TemplateState is CardState { Confirming: true } state) { state.Confirming = false; FocusConversion(false); return; }
        if (_actions is { } actions) actions.Close();
        else CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || e.Key != Key.Escape) return;
        Dismiss();
        e.Handled = true;
    }

    private void Release()
    {
        if (_surface is not null) _surface.DataContext = null;
        SetValue(StateKey, null);
        _images.Clear();
    }

    private void Update()
    {
        var data = Value;
        if (data is null) { Release(); return; }
        data.Validate();
        var picture = data.Picture is { } asset ? _images.Get(asset) : null;
        var state = new CardState(this, data, picture, _actions);
        SetValue(StateKey, state);
        if (_surface is not null) _surface.DataContext = state;
        _scroll?.ScrollToVerticalOffset(0);
    }

    private sealed class CardField
    {
        public string Name { get; }
        public string Text { get; }
        public string InsertName { get; }
        public WorksCommand Insert { get; }
        public Visibility InsertVisibility { get; }

        internal CardField(CellDataCard owner, WorksheetValueField field, CardState state, Actions? actions)
        {
            Name = field.Name;
            Text = field.Value.Kind == FormulaValueKind.Boolean ? field.Value.Number == 0 ? "否" : "是" :
                field.Value.Display(null, CultureInfo.CurrentCulture);
            if (Text.Length == 0) Text = "（空文本）";
            InsertName = $"将{field.Name}引用到 {actions?.Destination}";
            InsertVisibility = UiState.Visible(actions?.Insert is not null);
            Insert = new(() => actions?.Insert?.Invoke(field), () => owner.TemplateState == state && actions?.Insert is not null);
        }
    }

    private sealed class CardState : Bindable
    {
        private bool _confirming;
        private string _status = "";
        private readonly Actions? _actions;
        private readonly WorksheetRichValue _value;
        public string Title => _actions?.Creating == true ? "新建数据卡片" : _value.IsImage ? "单元格图像" : "数据卡片";
        public string Location => _actions?.Location ?? "";
        public string Name => _value.DisplayName;
        public string Type => _value.IsImage ? $"{_value.Picture!.Format.ToString().ToUpperInvariant()}   ·   {_value.Picture.PixelWidth} × {_value.Picture.PixelHeight}" : _value.TypeName;
        public string Source => _value.Source?.Provider ?? (_value.IsImage ? "嵌入工作簿" : "本地快照");
        public string Version => _value.Source is not { } source ? "" :
            source.Version.StartsWith("snapshot-", StringComparison.Ordinal) ? "文件快照  " + source.Version[9..] : "缓存版本  " + source.Version;
        public string Captured => _value.Source?.CapturedAt?.ToString("yyyy-MM-dd  HH:mm  zzz", CultureInfo.InvariantCulture) ?? "";
        public string FieldsLabel => $"字段   {Fields.Length}";
        public string FieldHint => _actions?.Creating == true ? "记录快照" : _actions?.Insert is not null ? $"插入公式到  {_actions.Destination}" : "只读";
        public string SaveLabel => $"创建到  {_actions?.Destination}";
        public string ImageLabel => _value.AlternateText ?? _value.DisplayName;
        public string Warning => _value.IsImage ? "只保留替代文本，移除图片。可撤销。" : "只保留名称，移除字段和来源。已有字段公式会失效。";
        public BitmapImage? Picture { get; }
        public ImmutableArray<CardField> Fields { get; }
        public Visibility PictureVisibility => UiState.Visible(Picture is not null);
        public Visibility FieldVisibility => UiState.Visible(!Fields.IsEmpty);
        public Visibility VersionVisibility => UiState.Visible(_value.Source is not null);
        public Visibility CapturedVisibility => UiState.Visible(_value.Source?.CapturedAt is not null);
        public Visibility ConvertVisibility => UiState.Visible(!Confirming && _actions?.Convert is not null);
        public Visibility SaveVisibility => UiState.Visible(_actions?.Save is not null);
        public Visibility ConfirmVisibility => UiState.Visible(Confirming);
        public Visibility StatusVisibility => UiState.Visible(Status.Length > 0);
        internal bool Confirming
        {
            get => _confirming;
            set
            {
                if (!Set(ref _confirming, value)) return;
                Notify(nameof(ConvertVisibility));
                Notify(nameof(ConfirmVisibility));
                Confirm.Requery();
            }
        }
        public string Status
        {
            get => _status;
            set { if (Set(ref _status, value)) Notify(nameof(StatusVisibility)); }
        }
        public WorksCommand Close { get; }
        public WorksCommand Convert { get; }
        public WorksCommand Confirm { get; }
        public WorksCommand Cancel { get; }
        public WorksCommand Save { get; }

        internal CardState(CellDataCard owner, WorksheetRichValue value, BitmapImage? picture, Actions? actions)
        {
            _value = value;
            _actions = actions;
            Picture = picture;
            Fields = [.. value.Fields.Select(field => new CardField(owner, field, this, actions))];
            Close = new(owner.Dismiss);
            Convert = new(() => { Status = ""; Confirming = true; owner.FocusConversion(true); });
            Cancel = new(() => { Confirming = false; owner.FocusConversion(false); });
            Confirm = new(() => actions?.Convert?.Invoke(), () => Confirming && owner.TemplateState == this);
            Save = new(() => actions?.Save?.Invoke(), () => owner.TemplateState == this);
            if (value.Picture is not null && picture is null) Status = "无法显示图片，已保留替代文字。";
        }
    }
}
