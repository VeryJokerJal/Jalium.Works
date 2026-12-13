using System.Collections.Immutable;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Controls;
using Jalium.UI.Documents;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private const string PictureFileFilter = "图片文件|*.png;*.jpeg;*.jpg;*.svg|SVG 矢量图片|*.svg|PNG 或 JPEG 图片|*.png;*.jpeg;*.jpg";

    private async Task InsertPictureAsync(bool linked = false)
    {
        if (!CanEdit || Session is not { } session || session.Snapshot.Document is not TextDocument document
            || Window.GetWindow(this) is not { } window || !_tools.Pictures.Commit())
            return;
        _tables?.Commit();
        if (!_tools.PageBands.Commit() || session.Snapshot.Document is not TextDocument baseline)
            return;
        document = baseline;
        var initial = session.Snapshot;
        var binding = CaptureSessionBinding();
        var position = ReadNavigationRange(document);
        var paragraph = position is { } range ? document.Paragraphs.First(p => p.Id == range.ParagraphId) : document.Paragraphs[^1];
        int offset = position?.Start ?? paragraph.Text.Length;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = linked ? "插入链接图片" : "插入正文图片",
            Filter = PictureFileFilter
        };
        if (dialog.ShowDialog(window) != true || !IsCurrentSessionBinding(binding))
            return;
        try
        {
            var source = PictureFileUri(dialog.FileName);
            var pictureId = Guid.NewGuid();
            var (asset, svg) = linked
                ? await WorksSourceAccess.ReadAsync(session, initial, pictureId, WorksSourceKind.Picture,
                    SourceTarget.FromLocation(source), ct => WordSdk.ReadPictureSourceAsync(source, SvgImageAsset.IsSvgPath(source), ct),
                    SessionLifetime)
                : await WordSdk.ReadPictureSourceAsync(source, SvgImageAsset.IsSvgPath(source), SessionLifetime);
            if (!ReferenceEquals(Session, session) || !CanEdit || !ReferenceEquals(session.Snapshot.Document, document))
            {
                Report?.Invoke("正文在选择图片时发生变化，请在新位置插入。");
                return;
            }
            var page = document.GetSectionLayouts()[CaretSectionIndex(document)].ResolvePage();
            double sourceWidth = svg?.Width ?? asset!.PixelWidth;
            double sourceHeight = svg?.Height ?? asset!.PixelHeight;
            double width = Math.Min(sourceWidth * .75, Math.Min(360, page.Width - page.Left - page.Right));
            double height = width * sourceHeight / sourceWidth;
            if (height > 360)
            {
                width *= 360 / height;
                height = 360;
            }
            var picture = new TextPicture(pictureId, asset?.Id ?? Guid.Empty, Math.Max(.01, width), Math.Max(.01, height),
                AlternateText: System.IO.Path.GetFileNameWithoutExtension(dialog.FileName))
            {
                LinkTarget = linked ? source : null, Svg = svg, IsSvgLink = linked && svg is not null
            };
            if (Execute(new SetParagraphPicture(paragraph.Id, picture, offset, asset)))
                _tools.Pictures.Show(picture.Id);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (IsCurrentSessionBinding(binding)) Report?.Invoke(error.Message); }
    }

    private static string PictureFileUri(string path) => new Uri(System.IO.Path.GetFullPath(path)).AbsoluteUri;

    private void LocatePicture(Guid paragraphId, Guid pictureId)
    {
        if (_editor is not { } editor)
            return;
        var paragraph = editor.Document.Blocks.OfType<Paragraph>()
            .FirstOrDefault(item => _paragraphMap.TryGetValue(item, out var identity) && identity.Id == paragraphId);
        if (paragraph is null)
            return;
        var runs = ReadInlines(paragraph.Inlines).ToImmutableArray();
        int offset = 0;
        foreach (var run in runs)
        {
            if (run.Picture is { } picture && picture.Id == pictureId)
            {
                if (GetBodyPosition(paragraph, offset) is { } first && GetBodyPosition(paragraph, offset + 1) is { } last)
                {
                    editor.Focus();
                    editor.Selection.Select(first, last);
                    if (editor is WordTextCanvas canvas) canvas.BringPictureIntoView(first, picture);
                    editor.InvalidateVisual();
                }
                return;
            }
            offset += run.Picture is null ? run.Text.Length : 1;
        }
    }

    private sealed class PictureTools : Bindable
    {
        private sealed record Entry(TextPicture Picture, Guid? ParagraphId = null, int? PageNumber = null)
        {
            internal DocumentEdit Update(TextPicture picture, RasterAsset? asset = null) => PageNumber is { } page
                ? new SetPagePicture(page, picture, asset)
                : new SetParagraphPicture(ParagraphId!.Value, picture, Asset: asset);

            internal DocumentEdit Remove() => ParagraphId is { } paragraph
                ? new DeleteParagraphPicture(paragraph, Picture.Id)
                : new DeletePagePicture(Picture.Id);

            internal bool StillExistsIn(TextDocument document) => ParagraphId is { } paragraph
                ? document.Paragraphs.FirstOrDefault(item => item.Id == paragraph)?.Runs.Any(run => run.Picture == Picture) == true
                : document.PagePictures.Contains(new TextPagePicture(PageNumber!.Value, Picture));
        }

        private readonly WordEditor _owner;
        private ImmutableArray<Entry> _entries = [];
        private int _index;
        private bool _isOpen, _loading, _changed, _awaitingApproval;
        private CancellationTokenSource? _readingLink;
        private string _name = "", _width = "", _height = "", _rotation = "", _opacity = "";
        private string _brightness = "0", _contrast = "0";
        private int _colorMode;
        private string _cropLeft = "", _cropTop = "", _cropRight = "", _cropBottom = "";
        private string _anchorX = "0", _anchorY = "0", _fixedPage = "";
        private string _distanceLeft = "0", _distanceTop = "0", _distanceRight = "0", _distanceBottom = "0";
        private int _wrapIndex, _horizontalIndex, _verticalIndex, _horizontalAlignmentIndex, _verticalAlignmentIndex, _wrapSideIndex;
        private bool _anchorLocked, _allowOverlap = true;

        internal PictureTools(WordEditor owner)
        {
            _owner = owner;
            Insert = new(() => _ = owner.InsertPictureAsync(), () => owner.CanEdit);
            InsertLinked = new(() => _ = owner.InsertPictureAsync(linked: true), () => owner.CanEdit);
            RefreshLink = new(() => _ = UpdateLinkAsync(changeSource: false), CanEditLink);
            ChangeLink = new(() => _ = UpdateLinkAsync(changeSource: true), CanEditLink);
            EmbedLink = new(() =>
            {
                if (Commit() && Current is { } entry)
                    owner.Execute(entry.Update(entry.Picture with { LinkTarget = null, IsSvgLink = false }));
            }, () => CanEditLink() && (HasPreview || Current?.Picture.Svg is not null));
            Toggle = new(() => { if (IsOpen) Close(); else Show(); }, () => !_entries.IsEmpty);
            CloseCommand = new(() => Close());
            Previous = new(() => Step(-1), () => _index > 0);
            Next = new(() => Step(1), () => _index + 1 < _entries.Length);
            Locate = new(() =>
            {
                if (!Commit() || Current is not { } entry) return;
                if (entry.PageNumber is { } page)
                {
                    owner.OpenPageView();
                    if (owner.IsPageViewOpen) owner._pageView?.NavigateOutlinePage(page);
                }
                else owner.LocatePicture(entry.ParagraphId!.Value, entry.Picture.Id);
            }, () => Current is not null);
            Copy = new(() => { if (Current is { } entry && Commit()) owner.CopyPicture(Current?.Picture ?? entry.Picture); },
                () => HasPreview);
            Apply = new(() => Commit(), () => owner.CanEdit && Current is not null && _changed);
            ResetColor = new(() =>
            {
                ColorMode = 0;
                Brightness = Contrast = "0";
                Commit();
            }, () => owner.CanEdit && Current is not null);
            ResetCrop = new(() =>
            {
                CropLeft = CropTop = CropRight = CropBottom = "0";
                Commit(resetSourceCrop: true);
            }, () => owner.CanEdit && Current is not null);
            Delete = new(() =>
            {
                if (Current is { } entry)
                    owner.Execute(entry.Remove());
            }, () => owner.CanEdit && Current is not null);
        }

        public WorksCommand Insert { get; }
        public WorksCommand InsertLinked { get; }
        public WorksCommand RefreshLink { get; }
        public WorksCommand ChangeLink { get; }
        public WorksCommand EmbedLink { get; }
        public WorksCommand Toggle { get; }
        public WorksCommand CloseCommand { get; }
        public WorksCommand Previous { get; }
        public WorksCommand Next { get; }
        public WorksCommand Locate { get; }
        public WorksCommand Copy { get; }
        public WorksCommand Apply { get; }
        public WorksCommand ResetColor { get; }
        public WorksCommand ResetCrop { get; }
        public WorksCommand Delete { get; }
        public bool IsOpen => _isOpen;
        internal bool HasPendingChange => _changed;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public bool IsReadOnly => !_owner.CanEdit;
        public bool IsEditable => _owner.CanEdit;
        public string Position => Current is null ? "" : $"第 {_index + 1} 张 · 共 {_entries.Length} 张";
        public Visibility LinkVisibility => UiState.Visible(Current?.Picture.LinkTarget is not null);
        private SourceTarget Source
        {
            get
            {
                try { return SourceTarget.FromLocation(Current?.Picture.LinkTarget); }
                catch (UriFormatException) { return new(WorksSourceScope.Web, null, "无效的网站地址"); }
            }
        }
        public string LinkTarget => Source.Location ?? Current?.Picture.LinkTarget?.Split('?', '#')[0] ?? "";
        public string LinkLabel => Source.Origin ?? System.IO.Path.GetFileName(LinkTarget);
        public string LinkStatus => _awaitingApproval ? "等待许可" : _readingLink is not null ? "更新中…" : HasPreview ? "已有预览" :
            Current?.Picture.Svg is not null ? "已保留 SVG" : "等待预览";
        private bool HasPreview => Current?.Picture is { } picture && (picture.AssetId != Guid.Empty || picture.Svg?.Drawing.Limited == false);
        public string AltText { get => _name; set => Change(ref _name, value); }
        public string Width { get => _width; set => Change(ref _width, value); }
        public string Height { get => _height; set => Change(ref _height, value); }
        public string Rotation { get => _rotation; set => Change(ref _rotation, value); }
        public string Opacity { get => _opacity; set => Change(ref _opacity, value); }
        public string Brightness { get => _brightness; set => Change(ref _brightness, value); }
        public string Contrast { get => _contrast; set => Change(ref _contrast, value); }
        public int ColorMode { get => _colorMode; set { if (value is 0 or 1) Change(ref _colorMode, value); } }
        public string CropLeft { get => _cropLeft; set => Change(ref _cropLeft, value); }
        public string CropTop { get => _cropTop; set => Change(ref _cropTop, value); }
        public string CropRight { get => _cropRight; set => Change(ref _cropRight, value); }
        public string CropBottom { get => _cropBottom; set => Change(ref _cropBottom, value); }
        public int WrapIndex
        {
            get => _wrapIndex;
            set
            {
                if (value is >= 0 and <= 6 && Change(ref _wrapIndex, value))
                {
                    Notify(nameof(FloatingVisibility));
                    Notify(nameof(WrapSideVisibility));
                    Notify(nameof(WrapDistanceVisibility));
                }
            }
        }
        public int HorizontalIndex { get => _horizontalIndex; set { if (value is >= 0 and <= 4) Change(ref _horizontalIndex, value); } }
        public int VerticalIndex { get => _verticalIndex; set { if (value is >= 0 and <= 3) Change(ref _verticalIndex, value); } }
        public int HorizontalAlignmentIndex
        {
            get => _horizontalAlignmentIndex;
            set { if (value is >= 0 and <= 3 && Change(ref _horizontalAlignmentIndex, value)) Notify(nameof(EditHorizontalOffset)); }
        }
        public int VerticalAlignmentIndex
        {
            get => _verticalAlignmentIndex;
            set { if (value is >= 0 and <= 3 && Change(ref _verticalAlignmentIndex, value)) Notify(nameof(EditVerticalOffset)); }
        }
        public int WrapSideIndex { get => _wrapSideIndex; set { if (value is >= 0 and <= 3) Change(ref _wrapSideIndex, value); } }
        public string FixedPage
        {
            get => _fixedPage;
            set
            {
                if (Change(ref _fixedPage, value)) Notify(nameof(FollowsText));
            }
        }
        public bool FollowsText => string.IsNullOrWhiteSpace(FixedPage);
        public string AnchorX { get => _anchorX; set => Change(ref _anchorX, value); }
        public string AnchorY { get => _anchorY; set => Change(ref _anchorY, value); }
        public string DistanceLeft { get => _distanceLeft; set => Change(ref _distanceLeft, value); }
        public string DistanceTop { get => _distanceTop; set => Change(ref _distanceTop, value); }
        public string DistanceRight { get => _distanceRight; set => Change(ref _distanceRight, value); }
        public string DistanceBottom { get => _distanceBottom; set => Change(ref _distanceBottom, value); }
        public bool AnchorLocked { get => _anchorLocked; set => Change(ref _anchorLocked, value); }
        public bool AllowOverlap { get => _allowOverlap; set => Change(ref _allowOverlap, value); }
        public bool EditHorizontalOffset => IsEditable && HorizontalAlignmentIndex == 0;
        public bool EditVerticalOffset => IsEditable && VerticalAlignmentIndex == 0;
        public Visibility FloatingVisibility => UiState.Visible(WrapIndex > 0);
        public Visibility WrapSideVisibility => UiState.Visible(WrapIndex is 1 or 5 or 6);
        public Visibility WrapDistanceVisibility => UiState.Visible(WrapIndex is 1 or 2 or 5 or 6);
        private Entry? Current => !_entries.IsEmpty && _index < _entries.Length ? _entries[_index] : null;

        private bool CanEditLink() => _owner.CanEdit && _readingLink is null && Current?.Picture.LinkTarget is not null;

        private async Task UpdateLinkAsync(bool changeSource)
        {
            if (!CanEditLink() || !Commit() || Current is not { Picture.LinkTarget: not null } entry ||
                _owner.Session is not { } session)
                return;

            var binding = _owner.CaptureSessionBinding();
            var snapshot = session.Snapshot;
            string? chosenFile = null;
            if (changeSource)
            {
                if (Window.GetWindow(_owner) is not { } window) return;
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择新的图片来源",
                    Filter = PictureFileFilter
                };
                if (dialog.ShowDialog(window) != true) return;
                chosenFile = PictureFileUri(dialog.FileName);
            }

            if (!_owner.IsCurrentSessionBinding(binding) || Current != entry || !IsOpen) return;
            using var request = CancellationTokenSource.CreateLinkedTokenSource(_owner.SessionLifetime);
            _readingLink = request;
            _awaitingApproval = chosenFile is null;
            Requery();
            try
            {
                var (asset, svg) = await WordSdk.ReadPictureUpdateAsync(session, snapshot, entry.Picture, chosenFile,
                    ConfirmAsync, request.Token);
                if (request.IsCancellationRequested || !_owner.IsCurrentSessionBinding(binding) || Current != entry) return;
                if (!_owner.CanEdit || !Commit() || session.Snapshot.Revision != snapshot.Revision ||
                    session.Snapshot.Document is not TextDocument current || !entry.StillExistsIn(current))
                {
                    _owner.Report?.Invoke("图片发生了变化，请重新更新来源。");
                    return;
                }

                var next = svg is not null ? WordSdk.UpdateSvgPreview(entry.Picture, svg, asset, chosenFile)
                    : WordSdk.UpdatePicturePreview(entry.Picture, asset!, chosenFile);
                if (next.Anchor is { UsesContour: true, Contour.Edited: false } anchor)
                    next = next with { Anchor = anchor with { Contour = DocumentOutput.CreateWordPictureContour(next, asset) } };
                if (next == entry.Picture || _owner.Execute(entry.Update(next, asset)))
                    _owner.SetStatus("图片预览已更新");
            }
            catch (OperationCanceledException) { }
            catch (WorksSdkException error) when (error.Diagnostic.Code == "SOURCE_ACCESS_DENIED")
            {
                if (_owner.IsCurrentSessionBinding(binding)) _owner.SetStatus("未读取图片来源，已保留原预览");
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (_owner.IsCurrentSessionBinding(binding) && !request.IsCancellationRequested)
                    _owner.Report?.Invoke("未能更新图片。请检查来源和当前修订，原预览已保留。");
            }
            finally
            {
                _readingLink = null;
                _awaitingApproval = false;
                Requery();
            }

            async ValueTask<bool> ConfirmAsync(WorksSourceRequest source, CancellationToken token)
            {
                if (!await _owner.ConfirmSourceAsync(source, token)) return false;
                _awaitingApproval = false;
                Notify(nameof(LinkStatus));
                return true;
            }
        }

        internal void Refresh(TextDocument document)
        {
            var previous = Current;
            _entries = document.Paragraphs.SelectMany(paragraph => paragraph.Runs
                .Where(run => run.Picture is not null).Select(run => new Entry(run.Picture!, ParagraphId: paragraph.Id)))
                .Concat(document.PagePictures.Select(placement => new Entry(placement.Picture, PageNumber: placement.PageNumber)))
                .ToImmutableArray();
            int index = previous is null ? -1 : Find(previous.Picture.Id);
            _index = index >= 0 ? index : Math.Clamp(_index, 0, Math.Max(0, _entries.Length - 1));
            if (previous != Current)
                Load();
            if (_entries.IsEmpty)
                SetOpen(false);
            Requery();
        }

        internal void Show(Guid? pictureId = null)
        {
            if (_entries.IsEmpty || !Commit() || _owner._tools.PageBands.IsOpen && !_owner._tools.PageBands.Close())
                return;
            _owner._tools.Navigation.Close();
            _owner._tools.TablesVisible = false;
            _owner._tools.Sections.Close();
            _owner.CloseReferences();
            if (pictureId is { } id)
            {
                int index = Find(id);
                if (index >= 0)
                    _index = index;
            }
            Load();
            SetOpen(true);
        }

        internal void ClearDocument()
        {
            SetOpen(false);
            _entries = [];
            _index = 0;
            Load();
        }

        internal bool Close()
        {
            if (IsOpen && !Commit())
                return false;
            SetOpen(false);
            return true;
        }

        internal bool Commit(bool resetSourceCrop = false)
        {
            if ((!_changed && !resetSourceCrop) || !_owner.CanEdit || Current is not { } entry)
                return true;
            if (!Number(Width, out double width) || width is < .01 or > 14_400 ||
                !Number(Height, out double height) || height is < .01 or > 14_400 || !Number(Rotation, out double rotation))
            {
                _owner.Report?.Invoke("请输入有效的图片宽度、高度和旋转角度。");
                return false;
            }
            if (!Number(Opacity, out double opacity) || opacity is < 0 or > 100)
            {
                _owner.Report?.Invoke("图片不透明度须介于 0% 和 100% 之间。");
                return false;
            }
            if (!Number(Brightness, out double brightness) || brightness is < -100 or > 100 ||
                !Number(Contrast, out double contrast) || contrast is < -100 or > 100)
            {
                _owner.Report?.Invoke("图片亮度和对比度须介于 −100% 和 100% 之间。");
                return false;
            }
            var color = new PictureColorAdjustments(brightness / 100, contrast / 100, ColorMode == 1);
            if (!Number(CropLeft, out double left) || !Number(CropTop, out double top) ||
                !Number(CropRight, out double right) || !Number(CropBottom, out double bottom))
            {
                _owner.Report?.Invoke("请输入每条边的裁剪百分比。");
                return false;
            }
            var crop = new ImageCrop(left / 100, top / 100, right / 100, bottom / 100);
            if (!crop.IsValid)
            {
                _owner.Report?.Invoke("左右或上下的裁剪合计必须小于 100%，且各边不得为负数。");
                return false;
            }
            var next = entry.Picture with { Width = width, Height = height, Rotation = rotation % 360,
                Crop = crop == new ImageCrop(0, 0, 0, 0) ? null : crop, AlternateText = AltText,
                Opacity = opacity == 100 ? null : opacity / 100, ColorAdjustments = color.IsIdentity ? null : color };
            if (next.Crop is not null || resetSourceCrop) next = next with { SourceCrop = null };
            int? fixedPage = null;
            if (WrapIndex > 0)
            {
                if (!FollowsText)
                {
                    if (!int.TryParse(FixedPage.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                        !TextPagePicture.ValidPage(number))
                    {
                        _owner.Report?.Invoke($"请输入 1 到 {DocumentValidation.MaximumFixedPages:N0} 之间的物理页码。");
                        return false;
                    }
                    fixedPage = number;
                }
                double x = 0, y = 0;
                if (HorizontalAlignmentIndex == 0 && !Number(AnchorX, out x) || VerticalAlignmentIndex == 0 && !Number(AnchorY, out y))
                {
                    _owner.Report?.Invoke("请输入有效的浮动图片偏移。");
                    return false;
                }
                var anchor = entry.Picture.Anchor ?? new TextPictureAnchor();
                if (WrapIndex is 1 or 2 or 5 or 6)
                {
                    if (!Number(DistanceLeft, out double spacingLeft) || !Number(DistanceTop, out double spacingTop) ||
                        !Number(DistanceRight, out double spacingRight) || !Number(DistanceBottom, out double spacingBottom) ||
                        spacingLeft < 0 || spacingTop < 0 || spacingRight < 0 || spacingBottom < 0)
                    {
                        _owner.Report?.Invoke("请输入有效的非负环绕间距。");
                        return false;
                    }
                    anchor = anchor with
                    {
                        DistanceLeft = spacingLeft, DistanceTop = spacingTop,
                        DistanceRight = spacingRight, DistanceBottom = spacingBottom
                    };
                }
                var horizontal = (TextPictureHorizontalReference)HorizontalIndex;
                var vertical = (TextPictureVerticalReference)VerticalIndex;
                if (fixedPage is not null)
                {
                    if (horizontal is not (TextPictureHorizontalReference.Page or TextPictureHorizontalReference.Margin))
                        horizontal = TextPictureHorizontalReference.Page;
                    if (vertical is not (TextPictureVerticalReference.Page or TextPictureVerticalReference.Margin))
                        vertical = TextPictureVerticalReference.Page;
                }
                next = next with
                {
                    Anchor = anchor with
                    {
                        Horizontal = horizontal, Vertical = vertical,
                        AnchorToCharacter = fixedPage is null && anchor.AnchorToCharacter,
                        HorizontalAlignment = (TextPictureAlignment)HorizontalAlignmentIndex,
                        VerticalAlignment = (TextPictureAlignment)VerticalAlignmentIndex,
                        X = x, Y = y, Wrap = (TextPictureWrap)(WrapIndex - 1),
                        WrapSide = (TextPictureWrapSide)WrapSideIndex, Locked = AnchorLocked, AllowOverlap = AllowOverlap
                    }
                };
            }
            else next = next with { Anchor = null };
            if (next.Anchor is { UsesContour: true } wrapping &&
                (wrapping.Contour is null || wrapping.Contour is { Edited: false } && next.Crop != entry.Picture.Crop) &&
                _owner.Session?.Snapshot.Document is TextDocument document)
            {
                var asset = document.Assets.GetValueOrDefault(next.AssetId);
                next = next with { Anchor = wrapping with { Contour = DocumentOutput.CreateWordPictureContour(next, asset) } };
            }
            if ((next != entry.Picture || fixedPage != entry.PageNumber) && !ApplyPlacement(entry, next, fixedPage))
                return false;
            _changed = false;
            Requery();
            return true;
        }

        private bool ApplyPlacement(Entry entry, TextPicture picture, int? fixedPage)
        {
            if (fixedPage == entry.PageNumber) return _owner.Execute(entry.Update(picture));
            if (_owner.Session?.Snapshot.Document is not TextDocument document) return false;

            var asset = document.Assets.GetValueOrDefault(picture.AssetId);
            if (fixedPage is { } page)
            {
                var edit = new SetPagePicture(page, picture, asset);
                return _owner.Execute(entry.PageNumber.HasValue ? edit : new EditBatch([entry.Remove(), edit]));
            }

            var position = _owner.ReadNavigationRange(document);
            var paragraph = position is { } range ? document.Paragraphs.First(p => p.Id == range.ParagraphId) : document.Paragraphs[^1];
            return _owner.Execute(new EditBatch([entry.Remove(),
                new SetParagraphPicture(paragraph.Id, picture, position?.Start ?? paragraph.Text.Length, asset)]));
        }

        internal void Requery()
        {
            Notify(nameof(IsReadOnly)); Notify(nameof(IsEditable)); Notify(nameof(Position));
            Notify(nameof(EditHorizontalOffset)); Notify(nameof(EditVerticalOffset));
            Notify(nameof(LinkVisibility)); Notify(nameof(LinkTarget)); Notify(nameof(LinkLabel)); Notify(nameof(LinkStatus));
            Insert.Requery(); InsertLinked.Requery(); RefreshLink.Requery(); ChangeLink.Requery(); EmbedLink.Requery();
            Toggle.Requery(); Previous.Requery(); Next.Requery(); Locate.Requery(); Copy.Requery();
            Apply.Requery(); ResetColor.Requery(); ResetCrop.Requery(); Delete.Requery();
        }

        private int Find(Guid pictureId)
        {
            for (int i = 0; i < _entries.Length; i++)
                if (_entries[i].Picture.Id == pictureId)
                    return i;
            return -1;
        }

        private void Step(int delta)
        {
            if (_index + delta < 0 || _index + delta >= _entries.Length || !Commit())
                return;
            _readingLink?.Cancel();
            _index += delta;
            Load();
        }

        private void Load()
        {
            _loading = true;
            var picture = Current?.Picture;
            AltText = picture?.AlternateText ?? "";
            Width = Format(picture?.Width); Height = Format(picture?.Height); Rotation = Format(picture?.Rotation);
            Opacity = Format((picture?.Opacity ?? 1) * 100);
            var color = picture?.ColorAdjustments ?? default;
            ColorMode = color.Grayscale ? 1 : 0;
            Brightness = (color.Brightness * 100).ToString("0.######", System.Globalization.CultureInfo.CurrentCulture);
            Contrast = (color.Contrast * 100).ToString("0.######", System.Globalization.CultureInfo.CurrentCulture);
            CropLeft = Format((picture?.Crop?.Left ?? 0) * 100); CropTop = Format((picture?.Crop?.Top ?? 0) * 100);
            CropRight = Format((picture?.Crop?.Right ?? 0) * 100); CropBottom = Format((picture?.Crop?.Bottom ?? 0) * 100);
            var anchor = picture?.Anchor ?? new TextPictureAnchor(DistanceLeft: 6, DistanceRight: 6);
            WrapIndex = picture?.Anchor is null ? 0 : (int)anchor.Wrap + 1;
            FixedPage = Current?.PageNumber?.ToString(CultureInfo.InvariantCulture) ?? "";
            HorizontalIndex = (int)anchor.Horizontal; VerticalIndex = (int)anchor.Vertical;
            HorizontalAlignmentIndex = (int)anchor.HorizontalAlignment; VerticalAlignmentIndex = (int)anchor.VerticalAlignment;
            WrapSideIndex = (int)anchor.WrapSide;
            AnchorX = Format(anchor.X); AnchorY = Format(anchor.Y);
            DistanceLeft = Format(anchor.DistanceLeft); DistanceTop = Format(anchor.DistanceTop);
            DistanceRight = Format(anchor.DistanceRight); DistanceBottom = Format(anchor.DistanceBottom);
            AnchorLocked = anchor.Locked; AllowOverlap = anchor.AllowOverlap;
            _loading = false;
            _changed = false;
            Requery();
        }

        private void SetOpen(bool value)
        {
            if (!value) _readingLink?.Cancel();
            if (Set(ref _isOpen, value, nameof(IsOpen)))
                Notify(nameof(Visibility));
        }

        private bool Change<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
        {
            if (!Set(ref field, value, name)) return false;
            if (!_loading)
            {
                _changed = true;
                Apply.Requery();
            }
            return true;
        }

        private static string Format(double? number) => number?.ToString("0.#####", CultureInfo.CurrentCulture) ?? "";
        private static bool Number(string value, out double number) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out number) && double.IsFinite(number);
    }
}
