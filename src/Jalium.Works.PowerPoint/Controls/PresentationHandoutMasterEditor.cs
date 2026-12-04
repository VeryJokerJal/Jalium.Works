using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

/// <summary>A templateable editor for the shared handout header, footer, date, page number, and paper color.</summary>
[TemplatePart(Name = "PART_MasterFields", Type = typeof(FrameworkElement))]
public sealed class PresentationHandoutMasterEditor : Control
{
    private Form? _form;
    private FrameworkElement? _fields;

    static PresentationHandoutMasterEditor() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PresentationHandoutMasterEditor),
        new FrameworkPropertyMetadata(typeof(PresentationHandoutMasterEditor)));

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(Form))]
    public void Configure(PresentationDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        _form = new Form(document);
        if (_fields is not null) _fields.DataContext = _form;
    }

    public override void OnApplyTemplate()
    {
        _fields?.ClearValue(DataContextProperty);
        base.OnApplyTemplate();
        _fields = GetTemplateChild("PART_MasterFields") as FrameworkElement;
        if (_fields is not null) _fields.DataContext = _form;
    }

    public bool TryPrepare([NotNullWhen(true)] out PresentationPrintMaster? master)
    {
        master = null;
        return _form is not null && _form.TryPrepare(out master);
    }

    private sealed class Form : Bindable
    {
        private readonly PresentationDocument _document;
        private readonly PresentationPrintMaster _master;
        private int _dateMode;
        private string _message = "";

        internal Form(PresentationDocument document)
        {
            _document = document;
            _master = document.HandoutMaster ?? new();
            Header = _master.Header?.Text ?? "";
            Footer = _master.Footer?.Text ?? "";
            FixedDate = _master.Date?.Text ?? "";
            ShowHeader = _master.Header?.Visible ?? true;
            ShowFooter = _master.Footer?.Visible ?? true;
            ShowPageNumber = _master.PageNumber?.Visible ?? true;
            Background = _master.Background ?? "";
            _dateMode = _master.Date switch
            {
                { Visible: true, AutomaticDate: true } => 1,
                { Visible: true } => 2,
                _ => 0
            };
        }

        public string Header { get; set; }
        public string Footer { get; set; }
        public string FixedDate { get; set; }
        public string Background { get; set; }
        public bool ShowHeader { get; set; }
        public bool ShowFooter { get; set; }
        public bool ShowPageNumber { get; set; }
        public int DateMode
        {
            get => _dateMode;
            set { if (Set(ref _dateMode, value)) Notify(nameof(FixedDateVisibility)); }
        }
        public Visibility FixedDateVisibility => DateMode == 2 ? Visibility.Visible : Visibility.Collapsed;
        public string Message => _message;
        public Visibility MessageVisibility => _message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        internal bool TryPrepare([NotNullWhen(true)] out PresentationPrintMaster? master)
        {
            master = null;
            try
            {
                if (DateMode is < 0 or > 2 || DateMode == 2 && string.IsNullOrWhiteSpace(FixedDate))
                    throw new InvalidDataException("请输入要打印的固定日期。");
                string background = Background.Trim().ToUpperInvariant();
                var updated = _master with
                {
                    Header = Field(_master.Header, Header, ShowHeader),
                    Footer = Field(_master.Footer, Footer, ShowFooter),
                    Date = _master.Date is null && DateMode == 0 ? null :
                        (_master.Date ?? new()) with { Text = FixedDate, Visible = DateMode != 0, AutomaticDate = DateMode == 1 },
                    PageNumber = _master.PageNumber is null && ShowPageNumber ? null :
                        (_master.PageNumber ?? new()) with { Visible = ShowPageNumber },
                    Background = background.Length == 0 ? null : background
                };
                updated.Validate(_document);
                master = updated;
                return true;
            }
            catch (InvalidDataException error)
            {
                if (Set(ref _message, error.Message, nameof(Message))) Notify(nameof(MessageVisibility));
                return false;
            }

            static PresentationMasterText? Field(PresentationMasterText? original, string text, bool visible) =>
                original is null && text.Length == 0 ? null : (original ?? new()) with { Text = text, Visible = visible };
        }
    }
}
