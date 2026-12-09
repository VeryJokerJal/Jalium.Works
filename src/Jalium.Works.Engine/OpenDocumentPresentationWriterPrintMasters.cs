using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenDocumentPresentation
{
    private static readonly XNamespace NumberStyle = NamespacePrefix + "datastyle:1.0";

    private static XElement PrintDateDefinition() => new(NumberStyle + "date-style", new XAttribute(Style + "name", PrintDateStyle),
        new XAttribute(NumberStyle + "automatic-order", "true"),
        new XElement(NumberStyle + "month", new XAttribute(NumberStyle + "style", "long")),
        new XElement(NumberStyle + "text", "/"),
        new XElement(NumberStyle + "day", new XAttribute(NumberStyle + "style", "long")),
        new XElement(NumberStyle + "text", "/"),
        new XElement(NumberStyle + "year", new XAttribute(NumberStyle + "style", "long")));

    private sealed partial class Writer
    {
        private const string NotesPaperName = "NotesPaper";
        private const string HandoutPaperName = "HandoutPaper";
        private const string HandoutLayoutName = "HandoutLayout";
        private readonly bool _hasNotes = document.NotesMaster is not null || document.NotesPaper is not null ||
            document.Slides.Any(slide => slide.Notes.Length != 0);
        private readonly bool _hasHandout = document.HandoutMaster is not null || document.HandoutPaper is not null;

        private XElement PresentationBody(IEnumerable<XElement> slides) => new(Office + "body", new XElement(Office + "presentation",
            PrintDeclarations(document.NotesMaster, "Notes"), PrintDeclarations(document.HandoutMaster, "Handout"), slides, WriteCustomShows()));

        private XElement PrintStyles()
        {
            var layouts = new List<XElement> { PageLayout("PageSize", new(document.Width, document.Height)) };
            var common = new XElement(Office + "styles");
            var masters = new XElement(Office + "master-styles");
            if (_hasHandout)
            {
                var paper = document.PrintPaper(handouts: true);
                var master = document.HandoutMaster ?? new();
                layouts.Add(PageLayout(HandoutPaperName, paper));
                if (!master.HandoutFrames.IsEmpty)
                    common.Add(new XElement(Style + "presentation-page-layout", new XAttribute(Style + "name", HandoutLayoutName),
                        master.HandoutFrames.Select(frame => new XElement(Presentation + "placeholder",
                            new XAttribute(Presentation + "object", "handout"), Frame(frame)))));
                masters.Add(new XElement(Style + "handout-master",
                    new XAttribute(Style + "page-layout-name", HandoutPaperName),
                    master.HandoutFrames.IsEmpty ? null : new XAttribute(Presentation + "presentation-page-layout-name", HandoutLayoutName),
                    PrintPageAttributes(master, _masterStyles, "Handout"),
                    master.HandoutFrames.Select(frame => new XElement(Draw + "page-thumbnail", Frame(frame), new XAttribute(Presentation + "class", "handout"))),
                    master.Artwork.Select(item => Shape(item, _masterStyles, includeIdentity: false)),
                    MasterFieldFrames(master, paper, _masterStyles)));
            }
            if (_hasNotes)
            {
                var paper = document.PrintPaper(handouts: false);
                layouts.Add(PageLayout(NotesPaperName, paper));
                var master = document.NotesMaster ?? new();
                var (thumbnail, body) = NotesFrames(paper, master);
                foreach (var slideMaster in _masters)
                    slideMaster.Add(new XElement(Presentation + "notes", new XAttribute(Style + "page-layout-name", NotesPaperName),
                        PrintPageAttributes(master, _masterStyles, "Notes"),
                        new XElement(Draw + "page-thumbnail", Frame(thumbnail), new XAttribute(Presentation + "class", "page")),
                        master.Artwork.Select(item => Shape(item, _masterStyles, includeIdentity: false)),
                        PrintTextFrame("notes", body, _masterStyles, [], placeholder: true),
                        MasterFieldFrames(master, paper, _masterStyles)));
            }
            masters.Add(_masters);
            if (_hasHiddenObjectLayer)
                masters.AddFirst(new XElement(Draw + "layer-set", new XElement(Draw + "layer",
                    new XAttribute(Draw + "name", HiddenObjectLayer), new XAttribute(Draw + "display", "none"))));
            return Root("document-styles", common, _masterStyles.Content(layouts.ToArray()), masters);
        }

        private XElement? NotesPage(string value, int number)
        {
            if (!_hasNotes) return null;
            var master = document.NotesMaster ?? new();
            var (thumbnail, body) = NotesFrames(document.PrintPaper(handouts: false), master);
            return new(Presentation + "notes", PrintPageAttributes(master, _contentStyles, "Notes"),
                new XElement(Draw + "page-thumbnail", Frame(thumbnail), new XAttribute(Presentation + "class", "page"),
                    new XAttribute(Draw + "page-number", number)),
                PrintTextFrame("notes", body, _contentStyles, value.ReplaceLineEndings("\n").Split('\n').Select(line => Inline(line)),
                    placeholder: value.Length == 0));
        }

        private static (LogicalBounds Thumbnail, PresentationMasterText Body) NotesFrames(PresentationPageSize paper, PresentationPrintMaster master)
        {
            double inset = Math.Min(36, Math.Min(paper.Width, paper.Height) / 12);
            double width = paper.Width - 2 * inset, height = paper.Height - 2 * inset;
            var thumbnail = master.SlideFrame ?? new LogicalBounds(inset, inset, width, height * .43);
            var body = master.NotesBody ?? new PresentationMasterText { PointSize = 12 };
            return (thumbnail, body with { Bounds = body.Bounds ?? new LogicalBounds(inset, inset + height * .48, width, height * .52) });
        }

        private static XElement PageLayout(string name, PresentationPageSize paper) => new(Style + "page-layout",
            new XAttribute(Style + "name", name), new XElement(Style + "page-layout-properties",
                new XAttribute(Fo + "page-width", Point(paper.Width)), new XAttribute(Fo + "page-height", Point(paper.Height)),
                new XAttribute(Style + "print-orientation", paper.Width >= paper.Height ? "landscape" : "portrait"),
                new XAttribute(Fo + "margin", "0pt")));

        private static IEnumerable<XAttribute> PrintPageAttributes(PresentationPrintMaster master, StyleWriter styles, string prefix)
        {
            var fields = new[] { master.Header, master.Footer, master.Date, master.PageNumber };
            var properties = new XElement(Style + "drawing-page-properties", Paint(master.Background));
            for (int index = 0; index < fields.Length; index++)
            {
                var (kind, declaration, _) = PrintFields[index];
                var field = fields[index];
                if (field is not null)
                    properties.SetAttributeValue(Presentation + ("display-" + kind), field.Visible ? "true" : "false");
                if (field is not null && declaration.Length != 0)
                    yield return new(Presentation + $"use-{declaration}-name", prefix + declaration);
            }
            yield return new(Draw + "style-name", styles.Register("drawing-page", properties));
        }

        private static IEnumerable<XElement> PrintDeclarations(PresentationPrintMaster? master, string prefix)
        {
            if (master is null) yield break;
            var fields = new[] { master.Header, master.Footer, master.Date };
            for (int index = 0; index < fields.Length; index++)
            {
                if (fields[index] is not { } field) continue;
                string declaration = PrintFields[index].Name;
                yield return new(Presentation + (declaration + "-decl"), new XAttribute(Presentation + "name", prefix + declaration),
                    index == 2 ? new XAttribute(Presentation + "source", field.AutomaticDate ? "current-date" : "fixed") : null,
                    index == 2 && field.AutomaticDate ? new XAttribute(Style + "data-style-name", PrintDateStyle) : null,
                    field.Text);
            }
        }

        private static IEnumerable<XElement> MasterFieldFrames(PresentationPrintMaster master, PresentationPageSize paper, StyleWriter styles)
        {
            var fields = new[] { master.Header, master.Footer, master.Date, master.PageNumber };
            for (int index = 0; index < fields.Length; index++)
            {
                if (fields[index] is not { } field) continue;
                var (kind, _, marker) = PrintFields[index];
                var inline = index == 3
                    ? new XElement(marker, new XAttribute(Text + "select-page", "current"), "1") : new XElement(marker);
                yield return PrintTextFrame(kind, field.WithDefaultBounds(paper, top: index is 0 or 2, right: index is 2 or 3), styles, [inline]);
            }
        }

        private static XElement PrintTextFrame(string kind, PresentationMasterText field, StyleWriter styles,
            IEnumerable<object> paragraphs, bool placeholder = false)
        {
            string style = styles.Register("paragraph",
                new XElement(Style + "paragraph-properties", new XAttribute(Fo + "text-align", AlignmentValue(field.Alignment))),
                FontProperties(new(field.PointSize, field.Color, field.Bold, field.Italic,
                    LatinFont: field.FontFamily, EastAsianFont: field.EastAsianFont)));
            return new(Draw + "frame", Frame(field.Bounds!), new XAttribute(Presentation + "class", kind),
                new XAttribute(Draw + "text-style-name", style),
                kind == "notes" ? new XAttribute(Presentation + "placeholder", placeholder ? "true" : "false") : null,
                new XElement(Draw + "text-box", placeholder ? null : paragraphs.Select(content => new XElement(Text + "p",
                    new XAttribute(Text + "style-name", style), content))));
        }
    }
}
