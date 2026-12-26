using System.Collections.Immutable;
using System.Text;
using System.Xml.Linq;

namespace Jalium.Works.Engine;

internal static partial class OpenXmlFormat
{
    private static readonly Guid NestedTableGap = new("a1530255-975a-4869-adee-88bec06b6c3a");
    private static readonly Guid InheritedPageSetup = new("f4d17383-ae8f-4777-89ee-641f90f3e429");

    private static string InheritedPageSetupKey(int section) => $"section:{section}:inheritedPageSetup";

    private static TextDocument ReadText(PackageReader package, string part, XElement main,
        ImmutableArray<CompatibilityNotice>.Builder notices, out WordPackageLayout? nativeLayout)
    {
        var body = Child(main, "body") ?? throw new InvalidDataException("文字文档缺少正文。");
        var paragraphs = ImmutableArray.CreateBuilder<TextParagraph>();
        var tables = ImmutableArray.CreateBuilder<TextTable>();
        var comments = new WordCommentReader(package, part, notices);
        var notes = new WordNoteReader(package, part, notices);
        notes.Load();
        var revisions = new WordRevisionReader(package, part, notices);
        var permissions = new WordPermissionReader(package, part, notices);
        var navigation = new TextNavigationReader(package, part, body, notices, comments, permissions);
        var fieldSpans = new WordFieldSpanReader(package, body);
        var pictures = new WordPictureReader(package, part, notices);
        var figures = new WordFigureReader(package, part, main, notices);
        var controls = new WordContentControlReader(package, part, notices, pictures);
        string? glossary = controls.ReadGlossary();
        var watermarkReader = new WordWatermarkReader(package, pictures, notices);
        var numbering = new WordNumberingReader(package, part, pictures, notices);
        string? settingsPart = package.Related(part, "settings");
        var settings = settingsPart is null ? null : package.TryXml(settingsPart);
        var styles = ReadWordStyles(package, part, settings, notices, numbering, out var tableStyles);
        if (styles is null && !numbering.NumberingStyles.IsEmpty) styles = new TextStyleSheet([]);
        var styleIds = styles?.ParagraphStyles.Select(style => style.Id).ToHashSet(StringComparer.Ordinal);
        var tableStyleIds = tableStyles?.Styles.Select(style => style.Id).ToHashSet(StringComparer.Ordinal);
        var sectionEnds = new List<(Guid Paragraph, XElement Properties)>();
        var elements = body.Elements().ToArray();
        var editable = package.IdentityPart is null || package.IdentityIsReadable
            ? new Dictionary<XElement, Guid>(ReferenceEqualityComparer.Instance) : null;
        var bodyBlocks = editable is null ? null : ImmutableArray.CreateBuilder<WordSourceBodyBlock>(elements.Length);
        int tableIndex = 0;
        foreach (var element in elements)
        {
            package.CheckCancellation();
            int firstParagraph = paragraphs.Count;
            if (element.Name.LocalName == "p" && Child(Child(element, "pPr"), "sectPr") is { } separate &&
                paragraphs.Count != 0 && (sectionEnds.Count == 0 || sectionEnds[^1].Paragraph != paragraphs[^1].Id) &&
                revisions.ReadSeparateSectionMark(element, paragraphs[^1].Id))
            {
                AddSectionEnd(paragraphs[^1].Id, separate);
            }
            else if (element.Name.LocalName == "p")
            {
                var paragraph = ParseParagraph(element, package.Identity($"paragraph:{paragraphs.Count}"), part, notices, navigation, pictures,
                    numbering, revisions, notes, controls, sectionAtParagraph: true, figures: figures, styleIds: styleIds, fieldSpans: fieldSpans);
                paragraphs.Add(paragraph);
                if (element.Name.Namespace == main.Name.Namespace)
                    RememberWordParagraph(editable, element, paragraph.Id);
                if (Child(Child(element, "pPr"), "sectPr") is { } section)
                    AddSectionEnd(paragraph.Id, section);
            }
            else if (element.Name.LocalName == "sdt")
            {
                Guid id = package.Identity($"paragraph:{paragraphs.Count}");
                int pictureIndex = 0;
                bool directory = fieldSpans.ContainsDirectory(element);
                var control = directory ? null : controls.Read(element, id, 0, true, ref pictureIndex);
                if (directory)
                    notices.Add(Loss("DOC-FIELD-CONTAINER", part, "原生目录的内容控件外框随源 DOCX 保留。"));
                if (control is not null)
                    paragraphs.Add(new TextParagraph(id, [TextRun.FromContentControl(control)]));
                else
                    foreach (var paragraph in ChildrenDeep(element, "p").Where(p => p.Name.Namespace == main.Name.Namespace))
                    {
                        var projected = ParseParagraph(paragraph, package.Identity($"paragraph:{paragraphs.Count}"), part, notices,
                            navigation, pictures, numbering, revisions, notes, controls, styleIds: styleIds, fieldSpans: fieldSpans);
                        paragraphs.Add(projected);
                        RememberWordParagraph(editable, paragraph, projected.Id);
                    }
            }
            else if (element.Name.LocalName == "tbl" && ReadTable(element, package, $"table:{tableIndex}",
                         paragraphs.Count == 0 ? null : paragraphs[^1].Id, null, 1, tables,
                         part, notices, navigation, pictures, numbering, revisions, notes, controls, styleIds, tableStyleIds,
                         element.Name.Namespace == main.Name.Namespace ? editable : null))
                tableIndex++;
            else if (element.Name.Namespace == body.Name.Namespace && element.Name.LocalName is "bookmarkStart" or "bookmarkEnd")
                navigation.BodyMark(element);
            else if (element.Name.Namespace == body.Name.Namespace && element.Name.LocalName is "commentRangeStart" or "commentRangeEnd")
                navigation.CommentBoundary(element);
            else if (element.Name.LocalName != "sectPr")
            {
                foreach (var paragraph in ChildrenDeep(element, "p").Where(p => p.Name.Namespace == main.Name.Namespace))
                    paragraphs.Add(ParseParagraph(paragraph, package.Identity($"paragraph:{paragraphs.Count}"), part, notices, navigation, pictures, numbering, revisions, notes, controls, styleIds: styleIds));
                notices.Add(Loss("DOC-STRUCTURE", part, "表格、文档控件等复杂正文结构以文字投影显示。"));
            }
            bodyBlocks?.Add(DescribeWordBodyBlock(element, body.Name.Namespace, paragraphs.Count - firstParagraph,
                ReferenceEquals(element, elements[^1])));
        }

        if (Child(settings, "mailMerge") is not null)
            notices.Add(Loss("DOC-MAIL-MERGE-CONNECTION", part, "原生邮件合并连接和查询仍由源文件保留。可在 Jalium Word 中绑定本地数据副本。"));
        bool evenPages = PageFlag(Child(settings, "evenAndOddHeaders"));
        bool mirrored = PageFlag(Child(settings, "mirrorMargins"));
        bool topGutter = PageFlag(Child(settings, "gutterAtTop"));
        if (mirrored && topGutter)
            notices.Add(Loss("DOC-PAGE-BINDING", part, "源文件同时设置镜像页边距和顶部装订线，预览使用镜像页边距。"));
        var binding = mirrored ? TextPageBinding.Mirrored : topGutter ? TextPageBinding.Top : TextPageBinding.Standard;
        var protection = ReadWordEditingProtection(settings, part, notices);
        var compression = ReadPunctuationCompression(settings, part, notices);
        var layouts = new TextSectionLayout[sectionEnds.Count + 1];
        var watermarks = new Dictionary<TextPageVariant, TextPageWatermark?>[layouts.Length];
        var defaults = new PageSetup();
        for (int index = sectionEnds.Count; index >= 0; index--)
        {
            package.CheckCancellation();
            var properties = index == sectionEnds.Count ? Child(body, "sectPr") : sectionEnds[index].Properties;
            var fallback = index < sectionEnds.Count && Attr(Child(properties, "type"), "val") is "continuous" or "nextColumn"
                ? layouts[index + 1].Page : defaults;
            watermarks[index] = [];
            layouts[index] = ReadTextSection(package, part, properties, fallback, binding, index == 0 && evenPages,
                notices, index, watermarkReader, watermarks[index], styles);
        }
        var inheritedDecorations = new TextPageDecorations();
        for (int index = 0; index < layouts.Length; index++)
        {
            var sectionDecorations = new TextPageDecorations(layouts[index].Decorations?.Border,
                watermarks[index].GetValueOrDefault(TextPageVariant.Regular, inheritedDecorations.Regular),
                watermarks[index].GetValueOrDefault(TextPageVariant.First, inheritedDecorations.First),
                watermarks[index].GetValueOrDefault(TextPageVariant.Even, inheritedDecorations.Even));
            bool explicitDecoration = package.Identity(DecorationKey(index)) == DecorationMarker || sectionDecorations != inheritedDecorations;
            layouts[index] = layouts[index] with { Decorations = explicitDecoration ? sectionDecorations : null };
            inheritedDecorations = sectionDecorations;
        }
        var firstLayout = layouts[0];
        var breaks = ImmutableArray.CreateBuilder<TextSectionBreak>(sectionEnds.Count);
        for (int index = 0; index < sectionEnds.Count; index++)
        {
            var layout = layouts[index + 1];
            bool inheritsPage = layout.Page == layouts[index].Page &&
                package.Identity(InheritedPageSetupKey(index + 1)) == InheritedPageSetup;
            var columnIdentity = package.Identity(InheritedColumnsKey(index + 1));
            bool inheritsColumns = TextSectionFormatRevisions.SameColumns(layout.Columns, layouts[index].Columns) &&
                (columnIdentity == InheritedColumns || layout.Columns == new TextColumnLayout() && columnIdentity != ExplicitSectionProperty);
            breaks.Add(new(sectionEnds[index].Paragraph, layout.Start, inheritsPage ? null : layout.Page, layout.HeaderFooter,
                layout.PageNumberStart, layout.Decorations)
            {
                Columns = inheritsColumns ? null : layout.Columns,
                LineNumbering = layout.LineNumbering, DocumentGrid = layout.DocumentGrid
            });
        }
        if (package.RelationshipTypes(part).Any(type => type is not ("styles" or "settings" or "webSettings" or "fontTable" or "theme" or "header" or "footer" or "hyperlink" or "image" or "numbering" or
                "comments" or "commentsExtended" or "commentAnchors" or "footnotes" or "endnotes" or "customXml" or "glossaryDocument" or "chart" or "vbaProject")))
            notices.Add(Loss("DOC-RELATIONS", part, "部分未识别的关联对象需要在源文件中保留。"));
        if (paragraphs.Count == 0)
            paragraphs.Add(new TextParagraph(package.Identity("paragraph:0"), [new TextRun("")]));
        var characterStyles = styles?.CharacterStyles.Select(style => style.Id).ToImmutableHashSet(StringComparer.Ordinal)
            ?? ImmutableHashSet<string>.Empty;
        nativeLayout = editable is null ? null : new(IndexWordParagraphs(body, editable, characterStyles, package.Cancellation),
            bodyBlocks!.MoveToImmutable(), numbering.NativeListIds, characterStyles, fieldSpans.CanPatch,
            CanPatchWordEditingSettings(package, part, main.Name.Namespace, settingsPart, settings),
            CanPatchWordPunctuationCompression(settings, main.Name.Namespace))
        {
            ChartSources = figures.ChartSources,
            CanAppendFigures = main.Name == W + "document" && body.Name == W + "body"
        };

        var document = new TextDocument(package.Identity("document"), paragraphs.ToImmutable(), firstLayout.Page)
        {
            PageBinding = binding,
            FieldSpans = fieldSpans.Complete(() => notices.Add(Loss("DOC-FIELD", part, "部分正文多段域的边界随原文件保留。"))),
            Proofing = ReadWordDefaultProofing(package, part),
            Styles = styles,
            FontTable = ReadWordFontTable(package, part, notices),
            DefaultTabWidth = ReadWordDefaultTabWidth(settings, part, notices),
            IgnoreHangingIndentForNumberingTab = StyleFlag(Child(settings, "compat"), "doNotUseIndentAsNumberingTabStop") == true,
            KeepFloatingTablesOnPage = StyleFlag(Child(settings, "compat"), "doNotBreakWrappedTables") == true,
            Tables = TextTableFloatingPosition.AlignAnchors(tables.ToImmutable(), paragraphs.ToImmutable()),
            TableStyles = tableStyles,
            ListStyles = numbering.Styles,
            Lists = numbering.Lists,
            NumberingStyles = numbering.NumberingStyles,
            Assets = pictures.Assets,
            Figures = figures.Figures,
            HeaderFooter = firstLayout.HeaderFooter,
            FirstPageNumber = firstLayout.PageNumberStart,
            Columns = firstLayout.Columns == new TextColumnLayout() ? null : firstLayout.Columns,
            LineNumbering = firstLayout.LineNumbering,
            DocumentGrid = firstLayout.DocumentGrid,
            PunctuationCompression = compression,
            PageBackgroundColor = ReadWordBackground(main, part, notices),
            PageDecorations = firstLayout.Decorations,
            TrackTextRevisions = protection is { IsActive: true, Mode: TextEditingMode.TrackedChanges } || PageFlag(Child(settings, "trackRevisions")),
            EditingProtection = protection,
            NoteSettings = notes.Settings(settings),
            SectionBreaks = breaks.MoveToImmutable(),
            CustomXmlItems = controls.ReadItems(),
            NativeGlossaryXml = glossary
        };
        for (int index = 0; index < layouts.Length; index++)
        {
            var properties = index == sectionEnds.Count ? Child(body, "sectPr") : sectionEnds[index].Properties;
            ReadWordSectionRevision(package, part, properties, document, layouts[index], index, revisions, notices);
        }

        document = navigation.Complete(document);
        document = KeepKnownWordCharacterStyles(document with
        {
            CommentThreads = comments.Complete(document), Revisions = revisions.Complete(), StructureRevisions = revisions.Structure, Notes = notes.Complete(),
            EditableRanges = permissions.Complete(document)
        }, notices, part);
        document = revisions.ProjectParagraphMarks(document);
        if (TextParagraphBoundaries.Present(document)) nativeLayout = null;
        return TextReferenceFields.WithLinks(document);

        void AddSectionEnd(Guid paragraph, XElement properties)
        {
            if (sectionEnds.Count == TextSections.MaximumBreaks)
                throw new InvalidDataException("分节数量超出支持范围。");
            sectionEnds.Add((paragraph, properties));
        }
    }

    private static TextSectionLayout ReadTextSection(PackageReader package, string part, XElement? section, PageSetup inherited,
        TextPageBinding binding, bool evenPages, ImmutableArray<CompatibilityNotice>.Builder notices, int sectionIndex, WordWatermarkReader reader,
        Dictionary<TextPageVariant, TextPageWatermark?> watermarks, TextStyleSheet? styles)
    {
        if (section?.Elements().Any(element => element.Name.LocalName is not
                ("type" or "pgSz" or "pgMar" or "pgBorders" or "lnNumType" or "pgNumType" or "cols" or "docGrid" or "titlePg" or
                    "headerReference" or "footerReference" or "rtlGutter" or "sectPrChange")) == true)
            notices.Add(Loss("DOC-SECTION", part, "部分高级分节设置需要保留在源文件中。"));
        var layout = ReadWordSectionGeometry(section, inherited, binding, part, notices);
        var border = ReadWordPageBorder(section, part, notices);
        return layout with
        {
            HeaderFooter = ReadPageHeaderFooter(package, part, section, Child(section, "pgMar"), evenPages, notices, sectionIndex, reader, watermarks, styles),
            Decorations = border is null ? null : new TextPageDecorations(border)
        };
    }

    private static TextSectionLayout ReadWordSectionGeometry(XElement? section, PageSetup inherited, TextPageBinding binding,
        string part, ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        var kind = Attr(Child(section, "type"), "val");
        var start = kind switch
        {
            "continuous" => TextSectionStart.Continuous,
            "oddPage" => TextSectionStart.OddPage,
            "evenPage" => TextSectionStart.EvenPage,
            "nextColumn" => TextSectionStart.NextColumn,
            _ => TextSectionStart.NextPage
        };
        if (kind is not (null or "nextPage" or "continuous" or "oddPage" or "evenPage" or "nextColumn"))
            notices.Add(Loss("DOC-SECTION-START", part, "当前以另起一页呈现暂未支持的分节起始方式。"));

        var size = Child(section, "pgSz");
        var margins = Child(section, "pgMar");
        var page = new PageSetup(Measure(size, "w", inherited.Width), Measure(size, "h", inherited.Height),
            Measure(margins, "left", inherited.Left), Measure(margins, "top", inherited.Top),
            Measure(margins, "right", inherited.Right), Measure(margins, "bottom", inherited.Bottom))
        {
            Gutter = Measure(margins, "gutter", inherited.Gutter),
            GutterOnRight = PageFlag(Child(section, "rtlGutter"))
        };
        PageSetup resolved;
        try { resolved = DocumentValidation.TextPage(page, binding); }
        catch (InvalidDataException)
        {
            page = inherited;
            resolved = page.ResolveMargins(binding, 1);
            notices.Add(Loss("DOC-PAGE", part, "源文件的页幅或页边距超出支持范围，预览使用继承的页面设置。"));
        }

        var pageNumbers = Child(section, "pgNumType");
        string? initial = Attr(pageNumbers, "start");
        int parsedNumber = Integer(initial, -1);
        int? pageNumberStart = parsedNumber is >= 0 and <= 32767 ? parsedNumber : null;
        if ((initial is not null && pageNumberStart is null) || Attr(pageNumbers, "fmt") is not (null or "decimal") ||
            Attr(pageNumbers, "chapStyle") is not null || Attr(pageNumbers, "chapSep") is not null)
            notices.Add(Loss("DOC-SECTION-PAGE-NUMBER", part, "超出支持范围的起始页码和自定义编号格式需要保留在源文件中。"));
        return new(start, page, null, pageNumberStart)
        {
            PageBinding = binding,
            Columns = ReadWordColumns(Child(section, "cols"), resolved, part, notices),
            LineNumbering = ReadWordLineNumbering(Child(section, "lnNumType"), part, notices),
            DocumentGrid = ReadWordDocumentGrid(Child(section, "docGrid"), part, notices)
        };

        static double Measure(XElement? element, string attribute, double fallback) => Number(Attr(element, attribute), fallback * 20) / 20;
    }

    private static TextColumnLayout ReadWordColumns(XElement? element, PageSetup page, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices)
    {
        if (element is null) return new();
        double gap = Number(Attr(element, "space"), 720) / 20;
        bool separator = Attr(element, "sep") is "1" or "true" or "on";
        var slots = Items(element, "col").ToArray();
        bool equal = Attr(element, "equalWidth") is not ("0" or "false" or "off");
        var layout = new TextColumnLayout(equal ? Integer(Attr(element, "num"), 1) : slots.Length, gap, separator);
        if (!equal)
            layout = layout with
            {
                CustomColumns = slots.Select((slot, index) => new TextColumn(Number(Attr(slot, "w"), -1) / 20,
                    index == slots.Length - 1 ? 0 : Number(Attr(slot, "space"), gap * 20) / 20)).ToImmutableArray()
            };
        try { layout.GetColumns(page); }
        catch (InvalidDataException)
        {
            notices.Add(Loss("DOC-COLUMNS", part, "源文件的栏宽或间距超出支持范围，使用单栏显示。"));
            return new();
        }
        return layout;
    }

    private static bool ReadTable(XElement node, PackageReader package, string tableKey, Guid? anchor, Guid? parentCell, int depth,
        ImmutableArray<TextTable>.Builder tables, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices, TextNavigationReader navigation, WordPictureReader pictures, WordNumberingReader numbering,
        WordRevisionReader revisions, WordNoteReader notes, WordContentControlReader controls, HashSet<string>? styleIds,
        HashSet<string>? tableStyleIds, Dictionary<XElement, Guid>? editable)
    {
        if (depth > TextTableHierarchy.MaximumDepth || tables.Count + depth > TextTableHierarchy.MaximumTables)
            throw new InvalidDataException("表格数量或嵌套层数超出容量。");
        var rowElements = Items(node, "tr").ToArray();
        if (rowElements.Length == 0)
            return false;
        if (rowElements.Length > 12_000)
            throw new InvalidDataException("表格行数超出容量。");
        var widthProperties = Items(Child(node, "tblGrid"), "gridCol").ToArray();
        int columns = Math.Max(widthProperties.Length, rowElements.Max(row =>
            GridOmission(row, "gridBefore") + Items(row, "tc").Sum(CellSpan) + GridOmission(row, "gridAfter")));
        if (columns is < 1 or > 63)
            return false;

        int insertAt = tables.Count;
        Guid tableId = package.Identity(tableKey);
        var tableProperties = Child(node, "tblPr");
        bool unsupportedLayout = !package.UsesWorksIdentities &&
            tableProperties?.Elements().Any(item => item.Name.LocalName is not ("tblW" or "tblLayout" or "tblCellMar" or
                "tblStyle" or "tblLook" or "tblBorders" or "shd" or "tblStyleRowBandSize" or "tblStyleColBandSize")) == true;
        var design = ReadWordTableDesign(tableProperties, tableStyleIds, ref unsupportedLayout);
        var tableMargins = ReadWordTableMargins(Child(tableProperties, "tblCellMar"), ref unsupportedLayout);
        var layout = ReadWordTableLayout(Child(tableProperties, "tblLayout"), ref unsupportedLayout);
        var preferredWidth = ReadWordTableWidth(Child(tableProperties, "tblW"), ref unsupportedLayout);
        var floatingPosition = ReadWordTablePosition(tableProperties, ref unsupportedLayout);
        if (floatingPosition is not null && parentCell is not null)
        {
            floatingPosition = null;
            unsupportedLayout = true;
        }
        var rows = ImmutableArray.CreateBuilder<TextTableRow>(rowElements.Length);
        var rowMarks = new List<(int Index, XElement Element)>();
        var rowRevisions = ReadWordRowRevisions(rowElements, revisions, navigation);
        var vertical = new List<(CellRange Range, int CellIndex)>();
        var active = new Dictionary<int, int>();
        bool orphanMerge = false, recoveredContent = false;
        foreach (var sourceRow in node.Elements())
        {
            package.CheckCancellation();
            if (sourceRow.Name.Namespace == node.Name.Namespace && sourceRow.Name.LocalName is "commentRangeStart" or "commentRangeEnd")
                navigation.CommentBoundary(sourceRow);
            if (sourceRow.Name.LocalName != "tr") continue;
            int rowNumber = rows.Count;
            var row = sourceRow;
            if (rowRevisions.TryGetValue(rowNumber, out var change))
            {
                row = change.Projection;
                rowMarks.Add((rowNumber, change.Mark));
            }
            string rowKey = $"{tableKey}:row:{rowNumber}";
            Guid rowId = package.Identity(rowKey);
            navigation.TableRow(sourceRow, tableId, rowId);
            var cells = ImmutableArray.CreateBuilder<TextTableCell>();
            var next = new Dictionary<int, int>();
            var rowProperties = Child(row, "trPr");
            var rowExceptions = Child(row, "tblPrEx");
            if (!package.UsesWorksIdentities)
                unsupportedLayout |= rowProperties?.Elements().Any(item => item.Name.LocalName is not ("tblHeader" or "cantSplit" or "ins" or "del")) == true ||
                    rowExceptions?.Elements().Any(item => item.Name.LocalName is not ("tblCellMar" or "tblBorders")) == true;
            var rowMargins = ReadWordTableMargins(Child(rowExceptions, "tblCellMar"), ref unsupportedLayout);
            var rowBorders = ReadWordTableBorders(Child(rowExceptions, "tblBorders"), cell: false, ref unsupportedLayout);
            int occupied = 0;
            for (int before = GridOmission(row, "gridBefore"); occupied < before; occupied++)
                cells.Add(Empty($"{rowKey}:before:{occupied}"));
            int sourceCell = 0;
            foreach (var cell in row.Elements())
            {
                if (cell.Name.Namespace == row.Name.Namespace && cell.Name.LocalName is "commentRangeStart" or "commentRangeEnd")
                    navigation.CommentBoundary(cell);
                if (cell.Name.LocalName != "tc") continue;
                string key = $"{rowKey}:cell:{sourceCell++}";
                Guid cellId = package.Identity(key);
                int column = occupied;
                int span = CellSpan(cell);
                occupied += span;
                var text = ImmutableArray.CreateBuilder<TextParagraph>();
                var properties = Child(cell, "tcPr");
                var verticalMerge = Child(properties, "vMerge");
                string? mergeValue = Attr(verticalMerge, "val");
                // A continuation's displayed paragraph may belong to the merge's owner model rather than this source cell.
                var editableCell = ReferenceEquals(row, sourceRow) && row.Name.Namespace == node.Name.Namespace && cell.Name.Namespace == node.Name.Namespace &&
                    (verticalMerge is null || mergeValue == "restart") && Child(properties, "hMerge") is null ? editable : null;
                int childrenStart = tables.Count, childIndex = 0, nativeParagraph = 0;
                foreach (var block in ReadWordCellBlocks(cell))
                {
                    if (block.Name.LocalName == "p") AddParagraph(block);
                    else if (block.Name.LocalName is "commentRangeStart" or "commentRangeEnd") navigation.CommentBoundary(block);
                    else if (ReadTable(block, package, NestedWordTableKey(key, childIndex), text.Count == 0 ? null : text[^1].Id, cellId, depth + 1,
                        tables, part, notices, navigation, pictures, numbering, revisions, notes, controls, styleIds, tableStyleIds,
                        block.Parent == cell ? editableCell : null)) childIndex++;
                    else
                    {
                        unsupportedLayout = true;
                        foreach (var paragraph in ChildrenDeep(block, "p")) AddParagraph(paragraph);
                    }
                }
                if (text.Count == 0) text.Add(new(package.Identity($"{key}:p:0"), [new TextRun("")]));
                if (!package.UsesWorksIdentities)
                    unsupportedLayout |= properties?.Elements().Any(item => item.Name.LocalName is not
                        ("tcW" or "gridSpan" or "vMerge" or "tcBorders" or "shd" or "tcMar" or "vAlign")) == true;
                var model = new TextTableCell(cellId, text.ToImmutable(), span, ReadWordTableFill(Child(properties, "shd"), ref unsupportedLayout))
                {
                    Margins = ReadWordTableMargins(Child(properties, "tcMar"), ref unsupportedLayout),
                    Borders = ReadWordTableBorders(Child(properties, "tcBorders"), cell: true, ref unsupportedLayout),
                    PreferredWidth = ReadWordTableWidth(Child(properties, "tcW"), ref unsupportedLayout),
                    VerticalAlignment = ReadWordCellVerticalAlignment(Child(properties, "vAlign"), ref unsupportedLayout)
                };
                if (verticalMerge is not null)
                {
                    var end = new CellAddress(rowNumber, occupied - 1);
                    if (mergeValue == "restart")
                    {
                        next.Add(column, vertical.Count);
                        vertical.Add((new(new(rowNumber, column), end), cells.Count));
                    }
                    else if (mergeValue is null or "continue" && active.TryGetValue(column, out int group) &&
                        vertical[group].Range.Right == end.Column)
                    {
                        var (range, cellIndex) = vertical[group];
                        vertical[group] = (range with { End = end }, cellIndex);
                        next.Add(column, group);
                        if (tables.Count > childrenStart || TextTableGrid.HasContent(model) || cell.Descendants().Any(item => item.Name.LocalName is
                            "footnoteReference" or "endnoteReference" or "commentRangeStart" or "commentRangeEnd" or "commentReference" or
                            "permStart" or "permEnd" or "ins" or "del"))
                        {
                            recoveredContent = true;
                            var first = rows[range.Top];
                            var owner = first.Cells[cellIndex];
                            for (int child = childrenStart; child < tables.Count; child++)
                                if (tables[child].ParentCellId == cellId)
                                    tables[child] = tables[child] with { ParentCellId = owner.Id, AfterParagraphId = tables[child].AfterParagraphId ?? owner.Paragraphs[^1].Id };
                            rows[range.Top] = first with { Cells = first.Cells.SetItem(cellIndex,
                                owner with { Paragraphs = owner.Paragraphs.AddRange(model.Paragraphs) }) };
                            model = model with { Paragraphs = [new(package.Identity($"{key}:continuation"), [new TextRun("")])] };
                        }
                    }
                    else orphanMerge = true;
                }
                cells.Add(model);

                void AddParagraph(XElement paragraph)
                {
                    int index = nativeParagraph++;
                    if (package.UsesWorksIdentities && !paragraph.HasAttributes && paragraph.IsEmpty &&
                        package.Identity($"{key}:gap:{index}") == NestedTableGap) return;
                    var paragraphModel = ParseParagraph(paragraph, package.Identity($"{key}:p:{text.Count}"),
                        part, notices, navigation, pictures, numbering, revisions, notes, controls, allowFloatingPictures: false, styleIds: styleIds);
                    text.Add(paragraphModel);
                    if (paragraph.Parent == cell && paragraph.Name.Namespace == cell.Name.Namespace)
                        RememberWordParagraph(editableCell, paragraph, paragraphModel.Id);
                }
            }
            for (; occupied < columns; occupied++)
                cells.Add(Empty($"{rowKey}:cell:{sourceCell++}"));
            rows.Add(new TextTableRow(rowId, cells.ToImmutable(), PageFlag(Child(rowProperties, "tblHeader")))
            {
                KeepTogether = Child(rowProperties, "cantSplit") is { } keep ? PageFlag(keep) : null,
                CellMargins = rowMargins,
                Borders = rowBorders
            });
            active = next;
        }
        if (orphanMerge) notices.Add(Loss("DOC-TABLE-VERTICAL-MERGE", part, "无法与上一行对齐的纵向合并已作为独立单元格保留。"));
        if (recoveredContent) notices.Add(Loss("DOC-TABLE-MERGED-CONTENT", part, "续接格中的正文已追加到所属合并单元格。"));
        if (unsupportedLayout || ChildrenDeep(node, "hMerge").Any() ||
            ChildrenDeep(node, "gridBefore").Any() || ChildrenDeep(node, "gridAfter").Any())
            notices.Add(Loss("DOC-TABLE-LAYOUT", part, "源表格的部分行列版式、样式、旧式合并或省略格会按当前支持的网格转换。"));
        var modelRows = rows.MoveToImmutable();
        var widths = ReadWordTableGrid(columns, widthProperties, modelRows, preferredWidth);
        if (layout == TextTableLayout.Fixed && package.UsesWorksIdentities)
        {
            if (IsGridWidth(preferredWidth, widths.Sum(), widths.Length)) preferredWidth = null;
            var offsets = new double[widths.Length + 1];
            for (int column = 0; column < widths.Length; column++) offsets[column + 1] = offsets[column] + widths[column];
            modelRows = modelRows.Select(row =>
            {
                int column = 0;
                var cells = row.Cells.Select(cell =>
                {
                    double span = offsets[column + cell.ColumnSpan] - offsets[column];
                    column += cell.ColumnSpan;
                    return IsGridWidth(cell.PreferredWidth, span, cell.ColumnSpan) ? cell with { PreferredWidth = null } : cell;
                }).ToImmutableArray();
                return row with { Cells = cells };
            }).ToImmutableArray();
        }
        modelRows = revisions.ProjectRows(tableId, modelRows, rowMarks);
        tables.Insert(insertAt, new TextTable(tableId, anchor, widths, modelRows)
        {
            ParentCellId = parentCell,
            FloatingPosition = floatingPosition,
            VerticalMerges = vertical.Select(item => item.Range).Where(range => range.Bottom > range.Top).ToImmutableArray(),
            CellMargins = tableMargins,
            PreferredWidth = preferredWidth,
            Design = design,
            Layout = layout
        });
        return true;

        static bool IsGridWidth(TextTablePreferredWidth? width, double gridWidth, int columnCount) =>
            width is { Unit: TextTableWidthUnit.Points } && Math.Abs(width.Value - gridWidth) <= .025 * (columnCount + 1);
        static int CellSpan(XElement cell) => Math.Clamp(Integer(Attr(Child(Child(cell, "tcPr"), "gridSpan"), "val"), 1), 1, 63);
        static int GridOmission(XElement row, string name) => Math.Clamp(Integer(Attr(Child(Child(row, "trPr"), name), "val"), 0), 0, 63);
        TextTableCell Empty(string key) => new(package.Identity(key), [new(package.Identity($"{key}:p:0"), [new TextRun("")])]);
    }

    private static IEnumerable<XElement> ReadWordCellBlocks(XElement cell)
    {
        var stack = new Stack<XElement>(cell.Elements().Reverse());
        while (stack.TryPop(out var block))
        {
            if (block.Name.Namespace == cell.Name.Namespace && block.Name.LocalName is "p" or "tbl" or "commentRangeStart" or "commentRangeEnd")
                yield return block;
            else if (block.Name.LocalName != "tcPr")
                foreach (var child in block.Elements().Reverse()) stack.Push(child);
        }
    }

    private static string NestedWordTableKey(string cellKey, int index) => $"nested:{StableIds.From(cellKey, $"table:{index}"):N}";

    private static TextParagraph ParseParagraph(XElement paragraph, Guid id, string part,
        ImmutableArray<CompatibilityNotice>.Builder notices, TextNavigationReader navigation, WordPictureReader pictures,
        WordNumberingReader numbering, WordRevisionReader revisions, WordNoteReader notes, WordContentControlReader controls,
        bool sectionAtParagraph = false, bool allowFloatingPictures = true, WordFigureReader? figures = null, HashSet<string>? styleIds = null,
        WordFieldSpanReader? fieldSpans = null)
    {
        var properties = Child(paragraph, "pPr");
        bool paragraphMark = revisions.ReadParagraphMark(paragraph, properties, id);
        var formatting = ReadWordParagraphProperties(properties, id, numbering, styleIds, part, notices, out bool unsupportedLayout,
            current: true, sectionAtParagraph, paragraphMark);
        var changes = Items(properties, "pPrChange").ToArray();
        if (changes.Length == 1 && Child(changes[0], "pPr") is { } previous)
        {
            var before = ReadWordParagraphProperties(previous, id, numbering, styleIds, part, notices, out bool unsupportedPrevious);
            if (unsupportedPrevious || !revisions.AddStructure(changes[0], (revisionId, author, at) =>
                    new TextParagraphFormatRevision(revisionId, author, at, before)))
                revisions.Loss();
        }
        else if (changes.Length != 0)
            revisions.Loss();
        if (unsupportedLayout || paragraph.Elements().Any(item => !IsMathObject(item) && FigureChoice(item) is null && item.Name.LocalName is not ("pPr" or "r" or "proofErr" or "hyperlink" or "bookmarkStart" or "bookmarkEnd" or "fldSimple" or
                "commentRangeStart" or "commentRangeEnd" or "permStart" or "permEnd" or "ins" or "del" or "moveFrom" or "moveTo" or "sdt" or
                "moveFromRangeStart" or "moveFromRangeEnd" or "moveToRangeStart" or "moveToRangeEnd")))
            notices.Add(Loss("DOC-PARAGRAPH", part, "部分段落格式、修订或域仅显示可提取的文字。"));

        var runs = ImmutableArray.CreateBuilder<TextRun>();
        var positions = navigation.StartParagraph(id);
        var revisionPositions = revisions.StartParagraph(id);
        var fields = new WordFieldReader(() => positions.Offset, index => navigation.FieldIdentity(id, index),
            () => notices.Add(Loss("DOC-FIELD", part, "部分跨段、无效或超出容量的域仅随原文件保留。")));
        var ns = paragraph.Name.Namespace;
        int pictureIndex = 0, equationIndex = 0, controlIndex = 0;
        List<TextPhoneticGuide>? guides = null;
        int guideStart = -1;
        bool guideLoss = false;
        void GuideLoss()
        {
            if (guideLoss) return;
            guideLoss = true;
            notices.Add(Loss("DOC-PHONETIC-GUIDE", part, "部分注音的格式、范围或位置无法完整保留，已保留可读的正文。"));
        }

        foreach (var (run, inlineEvent) in WordBodyInlines(paragraph, ns))
        {
            if (inlineEvent == WordInlineEvent.GuideBegin)
            {
                guideStart = fields.IsVisible ? positions.Offset : -1;
                continue;
            }
            if (inlineEvent == WordInlineEvent.GuideEnd)
            {
                if (guideStart < 0 || !fields.IsVisible || guides?.Count >= TextPhoneticGuides.MaximumPerParagraph) GuideLoss();
                else if (ReadWordGuide(run, guideStart, positions.Offset - guideStart, GuideLoss) is { } guide) (guides ??= []).Add(guide);
                continue;
            }
            if (inlineEvent == WordInlineEvent.MoveBoundary)
            {
                revisionPositions.MoveBoundary(run);
                continue;
            }
            if (inlineEvent == WordInlineEvent.HiddenRevision)
            {
                if (fields.IsVisible) revisionPositions.Hidden(run, positions.Offset);
                else revisions.Loss();
                continue;
            }
            if (inlineEvent == WordInlineEvent.SimpleBegin)
            {
                fields.Begin(run, true);
                continue;
            }
            if (inlineEvent == WordInlineEvent.SimpleEnd)
            {
                fields.End(true);
                continue;
            }
            if (run.Name == ns + "drawing")
            {
                if (!fields.IsVisible) fields.Loss();
                else if (figures?.Read(run, id) != true && pictures.Read(run, id, pictureIndex++, allowFloatingPictures) is { } alternatePicture)
                    runs.Add(TextRun.FromPicture(alternatePicture));
                continue;
            }
            if (IsMathObject(run))
            {
                if (fields.IsVisible)
                {
                    Guid equationId = navigation.EquationIdentity(id, equationIndex++);
                    if (ReadWordEquation(run, equationId, part, notices) is { } equation)
                    {
                        runs.Add(TextRun.FromEquation(equation));
                        revisionPositions.Visible(run, positions.Offset, TextEquation.Anchor.ToString(), null);
                    }
                    else runs.Add(new TextRun("□"));
                    positions.AddText(1, run.Ancestors(ns + "hyperlink").FirstOrDefault());
                }
                else fields.Loss();
                continue;
            }
            if (run.Name.LocalName == "sdt")
            {
                if (!fields.IsVisible) { fields.Loss(); continue; }
                var control = controls.Read(run, id, controlIndex++, false, ref pictureIndex);
                var content = control is null ? new TextRun(ControlText(Child(run, "sdtContent"))) : TextRun.FromContentControl(control);
                if (content.Text.Length > 0)
                {
                    runs.Add(content);
                    revisionPositions.Visible(run, positions.Offset, content.Text, null);
                    positions.AddText(content.Text.Length, run.Ancestors(ns + "hyperlink").FirstOrDefault());
                }
                continue;
            }
            if (run.Name.LocalName != "r")
            {
                if (fields.IsVisible)
                {
                    if (run.Name.LocalName is "commentRangeStart" or "commentRangeEnd") positions.Comment(run);
                    else if (run.Name.LocalName is "permStart" or "permEnd") positions.Permission(run);
                    else positions.Mark(run);
                }
                else if (run.Name.LocalName is "bookmarkStart" or "bookmarkEnd" && fields.IsContentsEntryInstruction)
                    positions.Mark(run);
                else fields.Loss();
                continue;
            }
            var leaf = Child(run, "rPr");
            var format = ReadWordRunFormat(leaf);
            if (UnsupportedWordRunFormat(leaf)
                || run.Elements().Any(item => FigureChoice(item) is null && !IsWordObject(item) && item.Name.LocalName is not ("rPr" or "t" or "tab" or "br" or "cr" or "noBreakHyphen" or "drawing" or "fldChar" or "instrText" or "commentReference" or "footnoteReference" or "endnoteReference" or "lastRenderedPageBreak")))
                notices.Add(Loss("DOC-RUN", part, "部分嵌入对象或高级字符格式无法在编辑副本中保留。"));
            var buffer = new StringBuilder();
            var link = (run.Annotation<XElement>() ?? run).Ancestors(ns + "hyperlink").FirstOrDefault();
            if (link is not null && format.CharacterStyleId == "Hyperlink") format = format with { CharacterStyleId = null };
            foreach (var item in run.Elements())
            {
                if (item.Name.LocalName is "footnoteReference" or "endnoteReference")
                {
                    FlushText();
                    notes.Reference(item, id, positions.Offset, fields.IsVisible);
                }
                else if (item.Name.LocalName is "fldChar" or "instrText" or "commentReference")
                {
                    FlushText();
                    if (fieldSpans?.Consume(item, id, positions.Offset) == true) continue;
                    if (item.Name.LocalName == "fldChar") fields.Marker(item);
                    else if (item.Name.LocalName == "instrText") fields.Code(item.Value);
                    else if (fields.IsVisible) positions.Comment(item);
                    else fields.Loss();
                }
                else if ((item.Name.LocalName == "drawing" ? item : FigureChoice(item)) is { } drawing)
                {
                    FlushText();
                    if (!fields.IsVisible) fields.Loss();
                    else if (figures?.Read(drawing, id) != true && pictures.Read(drawing, id, pictureIndex++, allowFloatingPictures) is { } picture)
                        runs.Add(TextRun.FromPicture(picture));
                }
                else if (IsWordObject(item))
                {
                    FlushText();
                    if (!fields.IsVisible) fields.Loss();
                    else if (pictures.ReadObjectPreview(item, id, pictureIndex++) is { } preview)
                        runs.Add(TextRun.FromPicture(preview));
                }
                else
                    buffer.Append(item.Name.LocalName switch
                    {
                        "t" => item.Value, "tab" => "\t", "br" => ReadWordBreak(item).ToString(),
                        "cr" => "\n", "noBreakHyphen" => "‑", _ => ""
                    });
            }
            FlushText();

            void FlushText()
            {
                if (buffer.Length == 0)
                    return;
                string text = buffer.ToString();
                if (fields.Cache(text))
                {
                    runs.Add(new TextRun(text, format));
                    revisionPositions.Visible(run.Annotation<XElement>() ?? run, positions.Offset, text, Child(leaf, "rPrChange"));
                    positions.AddText(buffer.Length, link);
                }
                buffer.Clear();
            }
        }
        if (runs.Count == 0)
            runs.Add(new TextRun(""));
        revisionPositions.Complete();
        var result = positions.Apply(formatting with
        {
            Runs = runs.ToImmutable(),
            NativeParagraphId = uint.TryParse((string?)paragraph.Attribute(Word14 + "paraId"), System.Globalization.NumberStyles.AllowHexSpecifier,
                System.Globalization.CultureInfo.InvariantCulture, out uint nativeParagraphId) && nativeParagraphId is > 0 and <= int.MaxValue
                ? nativeParagraphId : null,
            Fields = fields.Complete(),
            Proofing = ReadWordParagraphProofing(paragraph, properties, part, notices)
        });
        return guides is null ? result : TextPhoneticGuides.Import(result, guides, GuideLoss);
    }

    private static void WriteText(PackageWriter package, TextDocument document, DocumentFormat format)
    {
        document = TextParagraphBoundaryProjection.Expand(document, out var paragraphMarks);
        const string part = "word/document.xml";
        var content = new List<XElement>();
        var relationships = new List<(string Id, string Type, string Target)> { ("rId1", "styles", "styles.xml") };
        WriteWordFontTable(package, document, relationships);
        if (format.AllowsWordVba() && document.VbaProject is { } project) WriteWordVba(package, project, relationships);
        var notes = new WordNoteWriter(package, document, relationships);
        var knownHyperlinkStyle = TextStyleResolver.HyperlinkStyleId(document.Styles);
        var hyperlinkStyleId = knownHyperlinkStyle ?? "Hyperlink";
        if (knownHyperlinkStyle is null && !document.NumberingStyles.IsEmpty)
        {
            var reserved = document.NumberingStyles.Select(style => style.Id)
                .Concat(document.Styles?.ParagraphStyles.Select(style => style.Id) ?? [])
                .Concat(document.Styles?.CharacterStyles.Select(style => style.Id) ?? []).ToHashSet(StringComparer.Ordinal);
            for (int index = 1; reserved.Contains(hyperlinkStyleId); index++)
                hyperlinkStyleId = "Hyperlink" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        var navigation = new TextNavigationWriter(package, document, new WordCommentWriter(package, document, relationships),
            new WordRevisionWriter(package, document, paragraphMarks), notes, new WordPermissionWriter(package, document), hyperlinkStyleId);
        var pictures = new WordPictureWriter(package, document.Assets);
        var figureWriter = new WordFigureWriter(package, relationships);
        var figureGroups = document.Figures.ToLookup(figure => figure.AnchorParagraphId);
        var controls = new WordContentControlWriter(package, document, relationships, pictures);
        var numbering = new WordNumberingWriter(package, document);
        var tableGroups = new TextTableHierarchy(TextTableFloatingPosition.AlignAnchors(document.Tables, document.Paragraphs));
        var tableStyles = new TextTableStyleResolver(document.TableStyles);
        var layouts = TextSections.Resolve(document);
        var sectionRevisions = document.StructureRevisions.OfType<TextSectionFormatRevision>()
            .ToDictionary(item => item.AfterParagraphId ?? Guid.Empty);
        var previousLayouts = sectionRevisions.Count == 0 ? layouts :
            TextSections.Resolve(TextSectionFormatRevisions.Restore(document, sectionRevisions.Values));
        if (numbering.HasLists) relationships.Add(("rIdNumbering", "numbering", "numbering.xml"));
        var theme = document.Styles?.Theme;
        if (theme is not null)
        {
            relationships.Add(("rIdTheme", "theme", "theme/theme1.xml"));
            package.Add("word/theme/theme1.xml", WriteWordTheme(theme), ThemeMime);
        }
        WriteTextSettings(package, relationships, layouts[0].HeaderFooter?.DifferentEvenPages == true, document.PageBinding, document.PunctuationCompression,
            document.TrackTextRevisions, document.PageBackgroundColor is not null, document.EditingProtection,
            notes.Properties(TextNoteKind.Footnote, document.NoteSettings), notes.Properties(TextNoteKind.Endnote, document.NoteSettings),
            theme, document.DefaultTabWidth, document.IgnoreHangingIndentForNumberingTab, document.KeepFloatingTablesOnPage,
            document.FontTable?.Families.Any(font => !font.Faces.IsEmpty) == true);
        int sectionIndex = 0;
        int tableIndex = 0;
        foreach (var table in tableGroups.At(null, null))
            content.Add(WriteTable(package, table, $"table:{tableIndex++}", tableGroups, navigation, pictures, numbering, controls, tableStyles));
        for (int index = 0; index < document.Paragraphs.Length; index++)
        {
            var paragraph = document.Paragraphs[index];
            package.Identity($"paragraph:{index}", paragraph.Id);
            bool sectionEnd = sectionIndex < document.SectionBreaks.Length && document.SectionBreaks[sectionIndex].AfterParagraphId == paragraph.Id;
            int pictureIndex = 0;
            var element = !sectionEnd && !navigation.HasAnnotations(paragraph.Id) && paragraph.Runs.Length == 1 && paragraph.Runs[0].ContentControl is { Block: true } block
                ? controls.Write(block, paragraph.Id, 0, ref pictureIndex, block: true)
                : WriteParagraph(paragraph, navigation, pictures, numbering, controls);
            bool separateSection = sectionEnd && navigation.Revisions.HasSeparateSectionMark(paragraph.Id);
            if (sectionEnd && !separateSection)
            {
                var properties = Child(element, "pPr");
                if (properties is null)
                {
                    properties = new XElement(W + "pPr");
                    element.AddFirst(properties);
                }
                var section = WriteSection(sectionIndex++);
                if (Child(properties, "pPrChange") is { } change) change.AddBeforeSelf(section);
                else properties.Add(section);
            }
            if (figureGroups.Contains(paragraph.Id)) element.Add(figureGroups[paragraph.Id].Select(figureWriter.Write));
            content.Add(element);
            if (separateSection)
                content.Add(navigation.Revisions.WriteSeparateSectionMark(paragraph.Id, WriteSection(sectionIndex++)));
            foreach (var table in tableGroups.At(null, paragraph.Id))
                content.Add(WriteTable(package, table, $"table:{tableIndex++}", tableGroups, navigation, pictures, numbering, controls, tableStyles));
        }
        controls.WriteParts();
        package.Main(part, WordPackageFormat.MainContentType(format),
            new XElement(W + "document", new XAttribute(XNamespace.Xmlns + "w", W), new XAttribute(XNamespace.Xmlns + "r", R),
                new XAttribute(XNamespace.Xmlns + "m", Omml),
                new XAttribute(XNamespace.Xmlns + "w14", Word14), new XAttribute(XNamespace.Xmlns + "w15", Word15),
                new XAttribute(XNamespace.Xmlns + "mc", MarkupCompatibility), new XAttribute(MarkupCompatibility + "Ignorable", "w14 w15"),
                pictures.Namespaces,
                document.PageBackgroundColor is { } paperColor ? new XElement(W + "background", new XAttribute(W + "color", ColorValue(paperColor))) : null,
                new XElement(W + "body", content, WriteSection(sectionIndex))));
        relationships.AddRange(pictures.Relationships);
        package.Relationships(part, relationships, navigation.Relationships.Concat(pictures.ExternalRelationships).ToArray());
        if (document.Styles is not null) package.Identity(StyleSheetIdentityKey, StyleSheetMarker);
        var styles = WriteTextStyles(navigation.HasLinks && knownHyperlinkStyle is null ? hyperlinkStyleId : null,
            numbering, document.Proofing, document.Styles);
        styles.Add(WriteWordTableStyles(document.TableStyles));
        var styleIds = Items(styles, "style").Select(style => Attr(style, "styleId")).ToHashSet(StringComparer.Ordinal);
        styles.Add(notes.Styles().Where(style => styleIds.Add(Attr(style, "styleId"))));
        package.Add("word/styles.xml", styles, "application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml");

        XElement WriteSection(int index)
        {
            var layout = layouts[index];
            var section = index == 0 ? null : document.SectionBreaks[index - 1];
            var bands = section is null ? document.HeaderFooter : section.HeaderFooter;
            var explicitDecoration = section is null ? document.PageDecorations : section.Decorations;
            if (explicitDecoration is not null) package.Identity(DecorationKey(index), DecorationMarker);
            if (section is { Page: null }) package.Identity(InheritedPageSetupKey(index), InheritedPageSetup);
            if (section is not null)
            {
                if (section.Columns is null) package.Identity(InheritedColumnsKey(index), InheritedColumns);
                else if (section.Columns == new TextColumnLayout()) package.Identity(InheritedColumnsKey(index), ExplicitSectionProperty);
            }

            var mark = sectionRevisions.GetValueOrDefault(section?.AfterParagraphId ?? Guid.Empty);
            return new XElement(W + "sectPr",
                WritePageHeaderFooter(package, bands, relationships, index, layout, index == 0 ? null : layouts[index - 1].Decorations, document.Assets),
                WriteWordSectionGeometry(layout),
                mark is null ? null : navigation.Revisions.SectionFormat(mark, WordPreviousSectionGeometry(layout, previousLayouts[index],
                    TextSectionFormatRevisions.Capture(document, index), mark.Previous)));
        }
    }

    private static XElement WriteParagraph(TextParagraph paragraph, TextNavigationWriter navigation, WordPictureWriter pictures,
        WordNumberingWriter numbering, WordContentControlWriter controls)
    {
        var properties = WriteWordParagraphProperties(paragraph, numbering.WriteParagraphStyle(paragraph),
            numbering.WriteNumbering(paragraph));
        navigation.Revisions.WriteParagraphMark(paragraph.Id, properties);
        if (navigation.Revisions.ParagraphFormat(paragraph.Id, numbering) is { } format) properties.Add(format);
        var result = new XElement(W + "p", navigation.NativeParagraphIdentity(paragraph), properties.HasElements ? properties : null);
        int pictureIndex = 0, equationIndex = 0, controlIndex = 0;
        if (paragraph.Links.IsEmpty && paragraph.Bookmarks.IsEmpty && paragraph.Fields.IsEmpty &&
            paragraph.PhoneticGuides.IsEmpty && !navigation.HasAnnotations(paragraph.Id))
            result.Add(paragraph.Runs.Select(WriteContent));
        else
            navigation.Append(result, paragraph, WriteContent);
        if (paragraph.Fields.Any(field => TextBibliography.IsCitation(field.Definition.Code)))
            controls.WrapCitations(result);
        return result;

        XElement WriteContent(TextRun run)
        {
            if (run.ContentControl is { } control) return controls.Write(control, paragraph.Id, controlIndex++, ref pictureIndex);
            if (run.Equation is { } equation)
            {
                navigation.EquationIdentity(paragraph.Id, equationIndex++, equation.Id);
                return WriteWordEquation(equation);
            }
            return run.Picture is { } picture ? pictures.Write(picture, paragraph.Id, pictureIndex++) : WriteProofedRun(run, paragraph.Proofing);
        }
    }

    private static XElement WriteWordParagraphProperties(TextParagraph paragraph, XElement? style, XElement? numbering)
    {
        var properties = new XElement(W + "pPr", style, WriteWordPagination(paragraph.Pagination), numbering,
            paragraph.SuppressLineNumbering ? new XElement(W + "suppressLineNumbers") : null,
            WriteWordTabs(paragraph.Layout),
            ParagraphFlag("kinsoku", paragraph.Typography?.UseKinsoku),
            ParagraphFlag("autoSpaceDE", paragraph.Typography?.SpaceLatin),
            ParagraphFlag("autoSpaceDN", paragraph.Typography?.SpaceDigits),
            WriteWordDirection(paragraph.Layout),
            ParagraphFlag("snapToGrid", paragraph.Typography?.SnapToGrid),
            WriteWordSpacing(paragraph.Layout),
            WriteWordParagraphIndent(paragraph.Layout, paragraph.Numbering));
        if (paragraph.ExplicitAlignment || paragraph.Alignment != ParagraphAlignment.Left)
            properties.Add(WriteWordStyleAlignment(paragraph.Alignment));
        if (paragraph.OutlineLevel is { } level)
            properties.Add(new XElement(W + "outlineLvl", new XAttribute(W + "val", level == 0 ? 9 : level - 1)));
        if (paragraph.Proofing is { } proofing && (proofing.Language is not null || proofing.Disabled))
            properties.Add(new XElement(W + "rPr", WriteProofingProperties(proofing.Language, proofing.Disabled)));
        return properties;

        static XElement? ParagraphFlag(string name, bool? enabled) => enabled is { } value
            ? new XElement(W + name, new XAttribute(W + "val", value ? "1" : "0")) : null;
    }

    private static XElement WriteTable(PackageWriter package, TextTable table, string key, TextTableHierarchy tables,
        TextNavigationWriter navigation, WordPictureWriter pictures,
        WordNumberingWriter numbering, WordContentControlWriter controls, TextTableStyleResolver tableStyles)
    {
        package.Identity(key, table.Id);
        bool isFixed = table.Layout == TextTableLayout.Fixed;
        var properties = new XElement(W + "tblPr",
            table.Design?.StyleId is { } style ? StyleProperty("tblStyle", style) : null,
            WriteWordTablePosition(table.FloatingPosition),
            WriteWordBandSizes(table.Design?.RowBandSize, table.Design?.ColumnBandSize),
            WriteWordTableWidth("tblW", table.PreferredWidth, isFixed ? table.ColumnWidths.Sum() : null),
            WriteWordTableBorders("tblBorders", tableStyles.ForTable(table).DirectTableBorders),
            WriteWordTableFill(table.Design?.Fill),
            new XElement(W + "tblLayout", new XAttribute(W + "type", isFixed ? "fixed" : "autofit")),
            WriteWordTableMargins("tblCellMar", table.CellMargins), WriteWordTableLook(table.Design?.Look));
        var grid = new XElement(W + "tblGrid", table.ColumnWidths.Select(width => new XElement(W + "gridCol", new XAttribute(W + "w", Twips(width)))));
        var physical = TextStructureRevisions.PhysicalRows(table, navigation.Revisions.TableRows(table.Id)).ToArray();
        var slots = new TextTableGrid(physical.Length == table.Rows.Length ? table : table with { Rows = [.. physical.Select(item => item.Row)] });
        var rows = physical.Select((entry, rowIndex) =>
        {
            var (row, revision) = entry;
            string rowKey = $"{key}:row:{rowIndex}";
            package.Identity(rowKey, row.Id);
            var margins = WriteWordTableMargins("tblCellMar", row.CellMargins);
            var borders = WriteWordTableBorders("tblBorders", row.Borders);
            return new XElement(W + "tr", margins is null && borders is null ? null : new XElement(W + "tblPrEx", borders, margins),
                row.KeepTogether.HasValue || row.Header || revision is not null ? new XElement(W + "trPr",
                    WriteWordTableRowKeep(row.KeepTogether),
                    row.Header ? new XElement(W + "tblHeader") : null,
                    revision is null ? null : navigation.Revisions.RowMark(revision)) : null,
                slots.Row(rowIndex).Select(slot =>
                {
                    var cell = slot.Cell;
                    string cellKey = $"{rowKey}:cell:{slot.Index}";
                    package.Identity(cellKey, cell.Id);
                    double width = table.ColumnWidths.Skip(slot.Range.Left).Take(cell.ColumnSpan).Sum();
                    return new XElement(W + "tc",
                        new XElement(W + "tcPr",
                            WriteWordTableWidth("tcW", cell.PreferredWidth, isFixed ? width : null),
                            cell.ColumnSpan != 1 ? new XElement(W + "gridSpan", new XAttribute(W + "val", cell.ColumnSpan)) : null,
                            slot.Range.Top != slot.Range.Bottom
                                ? new XElement(W + "vMerge", slot.IsOwner ? new XAttribute(W + "val", "restart") : null) : null,
                            WriteWordTableBorders("tcBorders", cell.Borders),
                            WriteWordTableFill(cell.Fill),
                            WriteWordTableMargins("tcMar", cell.Margins),
                            cell.VerticalAlignment != TextTableVerticalAlignment.Top ? new XElement(W + "vAlign",
                                new XAttribute(W + "val", cell.VerticalAlignment == TextTableVerticalAlignment.Center ? "center" : "bottom")) : null),
                        slot.Index == 0 ? navigation.OpenTableBookmarks(row.Id) : null,
                        CellBlocks(cell, cellKey));
                }), navigation.CloseTableBookmarks(row.Id));
        });
        return new XElement(W + "tbl", properties, grid, rows);

        IEnumerable<XElement> CellBlocks(TextTableCell cell, string cellKey)
        {
            int childIndex = 0, nativeParagraph = 0;
            foreach (var child in ChildrenAfter(null)) yield return child;
            for (int index = 0; index < cell.Paragraphs.Length; index++)
            {
                var paragraph = cell.Paragraphs[index];
                package.Identity($"{cellKey}:p:{index}", paragraph.Id);
                nativeParagraph++;
                yield return WriteParagraph(paragraph, navigation, pictures, numbering, controls);
                bool lastWasTable = false;
                foreach (var child in ChildrenAfter(paragraph.Id)) { yield return child; lastWasTable = true; }
                if (lastWasTable && index == cell.Paragraphs.Length - 1) yield return Gap();
            }

            IEnumerable<XElement> ChildrenAfter(Guid? anchor)
            {
                bool first = true;
                foreach (var child in tables.At(cell.Id, anchor))
                {
                    if (!first) yield return Gap();
                    yield return WriteTable(package, child, NestedWordTableKey(cellKey, childIndex++), tables, navigation, pictures, numbering, controls,
                        tableStyles);
                    first = false;
                }
            }

            XElement Gap()
            {
                package.Identity($"{cellKey}:gap:{nativeParagraph++}", NestedTableGap);
                return new XElement(W + "p");
            }
        }

        static int Twips(double value) => (int)Math.Round(value * 20);
    }

    private static string RoleName(ParagraphRole role) => role switch
    {
        ParagraphRole.Title => "Title", ParagraphRole.Heading => "Heading1", ParagraphRole.Subheading => "Heading2",
        ParagraphRole.Caption => "Caption", _ => "Normal"
    };

    internal static string? WordParagraphStyleName(TextParagraph paragraph)
        => paragraph.StyleId ?? (paragraph.Numbering?.ParagraphStyleId is { Length: > 0 } listStyle
            ? listStyle : paragraph.Role == ParagraphRole.Body ? null : RoleName(paragraph.Role));

    private static XElement WriteRun(TextRun run)
    {
        var properties = WriteWordRunFormat(run.Format);
        var item = new XElement(W + "r", properties.HasElements ? properties : null);
        var value = run.Text.Contains(TextColumnLayout.Break)
            ? string.Join(TextColumnLayout.Break, run.Text.Split(TextColumnLayout.Break).Select(text => text.ReplaceLineEndings("\n")))
            : run.Text.ReplaceLineEndings("\n");
        int start = 0;
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] is not ('\t' or '\n' or TextColumnLayout.Break or TextParagraphPagination.PageBreak))
                continue;
            if (i > start)
                item.Add(Literal(W + "t", value[start..i]));
            item.Add(new XElement(W + (value[i] == '\t' ? "tab" : "br"), value[i] switch
            {
                TextColumnLayout.Break => new XAttribute(W + "type", "column"),
                TextParagraphPagination.PageBreak => new XAttribute(W + "type", "page"),
                _ => null
            }));
            start = i + 1;
        }
        if (start < value.Length || value.Length == 0)
            item.Add(Literal(W + "t", value[start..]));
        return item;
    }

    private static XElement WriteTextStyles(string? generatedHyperlinkStyle, WordNumberingWriter numbering, TextProofingSettings? proofing, TextStyleSheet? sheet)
    {
        var styles = new XElement(W + "styles", new XAttribute(XNamespace.Xmlns + "w", W));
        var defaultRun = WriteStyleRunFormat(sheet?.Defaults) ?? new XElement(W + "rPr");
        if (proofing is { } options && (options.DefaultLanguage is not null || !options.Enabled))
            defaultRun.Add(WriteProofingProperties(options.DefaultLanguage, !options.Enabled));
        var defaultParagraph = WriteStyleParagraphFormat(sheet?.Defaults);
        if (defaultRun.HasElements || defaultParagraph is not null)
            styles.Add(new XElement(W + "docDefaults", defaultRun.HasElements ? new XElement(W + "rPrDefault", defaultRun) : null,
                defaultParagraph is not null ? new XElement(W + "pPrDefault", defaultParagraph) : null));
        if (sheet is not null)
            styles.Add(WriteNamedWordStyles(sheet, numbering));
        foreach (var role in sheet is null ? Enum.GetValues<ParagraphRole>() : [])
        {
            var name = RoleName(role);
            bool normal = role == ParagraphRole.Body;
            bool caption = role == ParagraphRole.Caption;
            var outline = role == ParagraphRole.Heading ? 0 : role == ParagraphRole.Subheading ? 1 : (int?)null;
            styles.Add(new XElement(W + "style",
                new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", name),
                normal ? new XAttribute(W + "default", 1) : null,
                new XElement(W + "name", new XAttribute(W + "val", name)),
                normal ? null : new XElement(W + "basedOn", new XAttribute(W + "val", "Normal")),
                normal ? null : new XElement(W + "next", new XAttribute(W + "val", "Normal")),
                new XElement(W + "qFormat"),
                new XElement(W + "pPr",
                    normal || caption ? null : new XElement(W + "keepNext"),
                    new XElement(W + "spacing", new XAttribute(W + "before", normal ? 0 : caption ? 40 : 180),
                        new XAttribute(W + "after", normal ? 140 : caption ? 130 : 170)),
                    outline is { } level ? new XElement(W + "outlineLvl", new XAttribute(W + "val", level)) : null),
                new XElement(W + "rPr",
                    new XElement(W + "rFonts", new XAttribute(W + "ascii", "Aptos"), new XAttribute(W + "hAnsi", "Aptos"), new XAttribute(W + "eastAsia", "Microsoft YaHei")),
                    normal || caption ? null : new XElement(W + "b"),
                    caption ? new XElement(W + "color", new XAttribute(W + "val", "4A5E56")) : null,
                    new XElement(W + "sz", new XAttribute(W + "val", role switch
                    {
                        ParagraphRole.Title => 58, ParagraphRole.Heading => 36, ParagraphRole.Subheading => 28,
                        ParagraphRole.Caption => 20, _ => 23
                    })))));
        }
        if (generatedHyperlinkStyle is not null)
            styles.Add(new XElement(W + "style", new XAttribute(W + "type", "character"), new XAttribute(W + "styleId", generatedHyperlinkStyle),
                new XElement(W + "name", new XAttribute(W + "val", "Hyperlink")),
                new XElement(W + "rPr", new XElement(W + "color", new XAttribute(W + "val", "315F9D")),
                    new XElement(W + "u", new XAttribute(W + "val", "single")))));
        styles.Add(numbering.WriteAdditionalStyles(sheet));
        return styles;
    }
}
