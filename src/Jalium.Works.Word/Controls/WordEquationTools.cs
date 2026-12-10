using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.UI.Documents;
using Jalium.UI.Media;
using Jalium.UI.Media.Imaging;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private static readonly DependencyProperty ProjectedEquationProperty = DependencyProperty.RegisterAttached(
        "ProjectedEquation", typeof(TextEquation), typeof(WordEditor), new PropertyMetadata(null));

    internal static TextEquation? ProjectedEquation(Inline inline) => inline.GetValue(ProjectedEquationProperty) as TextEquation;

    private static Run PresentEquation(TextEquation equation, WordTextCanvas? canvas, double width)
    {
        var marker = new Run(TextEquation.Anchor.ToString())
        {
            FontFamily = new FontFamily(canvas?.ObjectFontFamily ?? WordTextCanvas.DefaultObjectFont), Foreground = UiState.Brush("#226349")
        };
        if (canvas?.EquationSlotSize(equation, Math.Max(1, width)) is { } size)
        {
            marker.FontSize = size;
            marker.Foreground = Brushes.Transparent;
        }
        marker.SetValue(ProjectedEquationProperty, equation);
        AutomationProperties.SetName(marker, "公式 · " + LinearMath.Format(equation.Expression));
        return marker;
    }

    internal static BitmapImage DecodeEquationPreview(MathExpression expression, double points = 22, double maximumWidth = 224, double padding = 6)
    {
        byte[] bytes = DocumentOutput.RenderEquationPreview(expression, points, maximumWidth, padding);
        using var stream = new MemoryStream(bytes, writable: false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        return bitmap;
    }

    private sealed class EquationTools : Bindable, IDisposable
    {
        private readonly WordEditor _owner;
        private Guid _documentId;
        private EquationLocation? _active;
        private Guid? _paragraphId;
        private int _offset;
        private bool _open, _display;
        private string _source = "", _message = "";
        private BitmapImage? _preview;
        private MathExpression? _expression;

        internal EquationTools(WordEditor owner)
        {
            _owner = owner;
            Toggle = new(() => { if (IsOpen) Close(); else SelectAtCaret(); }, () => _owner.Session is not null);
            New = new(() => SelectAtCaret(forceNew: true), () => _owner.CanEdit);
            Previous = new(() => SelectRelative(-1));
            Next = new(() => SelectRelative(1));
            Apply = new(Commit, () => IsEditable && _paragraphId is not null && _expression is not null);
            Remove = new(Delete, () => _active is not null && _owner.CanEdit && !Tracking);
            Copy = new(CopyActive, () => _active is not null);
            Preset = new(value => { if (value is string text) Source = text; }, _ => IsEditable);
            PreviewPage = new(_owner.OpenPageView, () => _owner._pageView is not null && _owner.Session is not null && !_owner.IsPageViewOpen);
        }

        public WorksCommand Toggle { get; }
        public WorksCommand New { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand Apply { get; }
        public WorksCommand Remove { get; }
        public WorksCommand Copy { get; }
        public WorksCommand Preset { get; }
        public WorksCommand PreviewPage { get; }

        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public Visibility DisplayVisibility => UiState.Visible(_active is null);
        public Visibility ExistingVisibility => UiState.Visible(_active is not null);
        public Visibility ErrorVisibility => UiState.Visible(Message.Length != 0);
        public Visibility PreviewVisibility => UiState.Visible(Preview is not null);
        public bool IsEditable => _owner.CanEdit && !Tracking && (_active is null || !LinearMath.HasPreservedNodes(_active.Value.Equation.Expression));
        public bool IsReadOnly => !IsEditable;
        public bool Display { get => _display; set => Set(ref _display, value); }
        public string Source
        {
            get => _source;
            set { if (Set(ref _source, value ?? "")) UpdatePreview(); }
        }
        public BitmapImage? Preview => _preview;
        public string Message => _message;
        public string Heading => _active is { } active ? active.Equation.Display ? "独立公式" : "行内公式" : "插入公式";
        private TextDocument? Document => _owner.Session?.Snapshot.Document as TextDocument;
        private bool Tracking => Document?.TrackTextRevisions == true;

        internal void Close()
        {
            if (Set(ref _open, false, nameof(IsOpen))) Notify(nameof(Visibility));
            ReplacePreview(null);
        }

        internal void Refresh(TextDocument document)
        {
            if (_documentId != document.Id)
            {
                _documentId = document.Id;
                _active = null;
                _paragraphId = null;
                Close();
            }
            if (IsOpen && _active is { } old && Locations(document).FirstOrDefault(item => item.Equation.Id == old.Equation.Id) is { Equation: not null } current &&
                current.Equation != old.Equation) Configure(current, current.ParagraphId, current.Offset);
            Requery();
        }

        internal void Requery()
        {
            Notify(nameof(IsEditable));
            Notify(nameof(IsReadOnly));
            Toggle.Requery(); New.Requery(); Apply.Requery(); Remove.Requery(); Copy.Requery(); Preset.Requery(); PreviewPage.Requery();
        }

        internal void Show(Guid id)
        {
            if (Document is not { } doc || Locations(doc).FirstOrDefault(item => item.Equation.Id == id) is not { Equation: not null } location)
                return;
            Open();
            Configure(location, location.ParagraphId, location.Offset);
        }

        private void SelectAtCaret(bool forceNew = false)
        {
            _owner.CommitPendingInput();
            if (Document is not { } doc) return;
            var range = _owner.ReadNavigationRange(doc);
            EquationLocation? selected = null;
            if (!forceNew && range is { } caret)
            {
                var found = Locations(doc).FirstOrDefault(item => item.ParagraphId == caret.ParagraphId &&
                    (item.Offset == caret.Start || caret.Length == 0 && item.Offset + 1 == caret.Start));
                if (found.Equation is not null) selected = found;
            }
            Open();
            Configure(selected, range?.ParagraphId ?? doc.Paragraphs[0].Id, range?.Start ?? 0);
        }

        private void Open()
        {
            var tools = _owner._tools;
            if (!tools.PageBands.Close() || !tools.Pictures.Close()) return;
            tools.Sections.Close();
            tools.ContentControls.Close();
            tools.Protection.Close();
            tools.MailMerge.Close();
            tools.Mailing.Close();
            tools.Navigation.Close();
            tools.TablesVisible = false;
            _owner.CloseReferences();
            if (Set(ref _open, true, nameof(IsOpen))) Notify(nameof(Visibility));
        }

        private void Configure(EquationLocation? active, Guid? paragraph, int offset)
        {
            _active = active;
            _paragraphId = paragraph;
            _offset = offset;
            Display = active?.Equation.Display == true;
            string source = active is { } location ? LinearMath.Format(location.Equation.Expression) : "";
            Set(ref _source, source, nameof(Source));
            Notify(nameof(Heading));
            Notify(nameof(DisplayVisibility));
            Notify(nameof(ExistingVisibility));
            UpdatePreview();
            Requery();
        }

        private void UpdatePreview()
        {
            string message = Tracking ? "请关闭追踪修订后编辑公式。" : "";
            _expression = null;
            BitmapImage? preview = null;
            try
            {
                if (_active is { } active && LinearMath.HasPreservedNodes(active.Equation.Expression))
                {
                    message = "方框代表已保留的原生数学结构。该公式可保留和复制。";
                    preview = DecodeEquationPreview(active.Equation.Expression);
                }
                else if (!string.IsNullOrWhiteSpace(Source))
                {
                    _expression = LinearMath.Parse(Source);
                    preview = DecodeEquationPreview(_expression);
                }
            }
            catch (Exception error) when (error is FormatException or InvalidDataException or InvalidOperationException)
            {
                message = error.Message;
            }
            ReplacePreview(preview);
            if (Set(ref _message, message, nameof(Message))) Notify(nameof(ErrorVisibility));
            Apply.Requery();
        }

        private void Commit()
        {
            if (_paragraphId is not { } paragraph || _expression is not { } math) return;
            var equation = new TextEquation(_active?.Equation.Id ?? Guid.NewGuid(), math, _active?.Equation.Display ?? Display);
            Guid destination = _active is null && Display ? Guid.NewGuid() : paragraph;
            DocumentEdit edit = destination != paragraph ? new InsertDisplayEquation(paragraph, destination, equation)
                : new SetParagraphEquation(paragraph, equation, _active is null ? _offset : null);
            if (!_owner.Execute(edit)) return;
            int at = destination != paragraph ? 0 : _offset;
            _owner.NavigateTo(destination, at, 1);
            Configure(new(destination, at, equation), destination, at);
        }

        private void Delete()
        {
            if (_active is not { } active || !_owner.Execute(new DeleteParagraphEquation(active.ParagraphId, active.Equation.Id))) return;
            Configure(null, active.ParagraphId, active.Offset);
        }

        private void CopyActive()
        {
            if (_active is not { } active) return;
            try { CopyEquation(active.Equation); }
            catch (Exception error) when (error is not OutOfMemoryException) { _owner.Report?.Invoke(error.Message); }
        }

        private void SelectRelative(int delta)
        {
            if (Document is not { } doc) return;
            var items = Locations(doc).ToArray();
            if (items.Length == 0) return;
            int index = _active is { } current ? Array.FindIndex(items, item => item.Equation.Id == current.Equation.Id) : delta < 0 ? 0 : -1;
            var next = items[(index + delta + items.Length) % items.Length];
            _owner.NavigateTo(next.ParagraphId, next.Offset, 1);
            Configure(next, next.ParagraphId, next.Offset);
        }

        private void ReplacePreview(BitmapImage? image)
        {
            if (ReferenceEquals(_preview, image)) return;
            var old = _preview;
            _preview = image;
            Notify(nameof(Preview));
            Notify(nameof(PreviewVisibility));
            old?.Dispose();
        }

        private static IEnumerable<EquationLocation> Locations(TextDocument document)
        {
            foreach (var paragraph in document.Paragraphs)
            {
                int offset = 0;
                foreach (var run in paragraph.Runs)
                {
                    if (run.Equation is { } equation) yield return new(paragraph.Id, offset, equation);
                    offset += run.Text.Length;
                }
            }
        }

        public void Dispose() => ReplacePreview(null);
        private readonly record struct EquationLocation(Guid ParagraphId, int Offset, TextEquation Equation);
    }
}
