using System.Globalization;
using System.Runtime.CompilerServices;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private sealed partial class SectionTools
    {
        private string _pageWidth = "", _pageHeight = "", _marginLeft = "", _marginTop = "", _marginRight = "",
            _marginBottom = "", _gutterWidth = "", _pageSetupError = "";
        private PageSetup _previewPage = new();
        private TextPageBinding _previewBinding;
        private int _pageBindingChoice, _gutterSideChoice;
        private bool _sourcePageInherited, _inheritPageDraft, _loadingPageDraft;

        public WorksCommand TogglePageSetup { get; }
        public WorksCommand ResizePageDraft { get; }
        public WorksCommand InheritPageSetup { get; }
        public WorksCommand ApplyPageSetup { get; }

        public string PageWidth { get => _pageWidth; set => ChangePageMeasure(ref _pageWidth, value); }
        public string PageHeight { get => _pageHeight; set => ChangePageMeasure(ref _pageHeight, value); }
        public string MarginLeft { get => _marginLeft; set => ChangePageMeasure(ref _marginLeft, value); }
        public string MarginTop { get => _marginTop; set => ChangePageMeasure(ref _marginTop, value); }
        public string MarginRight { get => _marginRight; set => ChangePageMeasure(ref _marginRight, value); }
        public string MarginBottom { get => _marginBottom; set => ChangePageMeasure(ref _marginBottom, value); }
        public string GutterWidth { get => _gutterWidth; set => ChangePageMeasure(ref _gutterWidth, value); }

        public int PageBindingChoice
        {
            get => _pageBindingChoice;
            set
            {
                if (value is >= 0 and <= 2 && Set(ref _pageBindingChoice, value)) RefreshPagePreview();
            }
        }

        public int GutterSideChoice
        {
            get => _gutterSideChoice;
            set
            {
                if (value is 0 or 1 && Set(ref _gutterSideChoice, value)) ChangePageDraft();
            }
        }

        public string PageSetupError
        {
            get => _pageSetupError;
            private set
            {
                if (Set(ref _pageSetupError, value)) Notify(nameof(PageSetupErrorVisibility));
            }
        }

        public Visibility PageSetupErrorVisibility => UiState.Visible(PageSetupError.Length > 0);
        public Visibility FacingPageVisibility => UiState.Visible(_previewBinding == TextPageBinding.Mirrored);
        public Visibility GutterSideVisibility => UiState.Visible(DraftBinding != TextPageBinding.Top);
        public string DraftLeftLabel => !IsMirrored ? "左侧" : GutterSideChoice == 1 ? "外侧" : "内侧";
        public string DraftRightLabel => !IsMirrored ? "右侧" : GutterSideChoice == 1 ? "内侧" : "外侧";
        public string LeftPageLabel => _previewPage.GutterOnRight ? "奇数页" : "偶数页";
        public string RightPageLabel => _previewBinding != TextPageBinding.Mirrored ? "版心" : _previewPage.GutterOnRight ? "偶数页" : "奇数页";
        public bool IsPageDraftInherited => _inheritPageDraft;
        public double PagePreviewWidth => _previewPage.Width * PagePreviewScale;
        public double PagePreviewHeight => _previewPage.Height * PagePreviewScale;
        public Thickness LeftPagePadding => PreviewPadding(_previewPage.GutterOnRight ? 1 : 2);
        public Thickness RightPagePadding => PreviewPadding(_previewBinding == TextPageBinding.Mirrored && _previewPage.GutterOnRight ? 2 : 1);

        private TextPageBinding DraftBinding => (TextPageBinding)PageBindingChoice;
        private bool IsMirrored => DraftBinding == TextPageBinding.Mirrored;
        private double PagePreviewScale => Math.Min(50 / _previewPage.Width, 62 / _previewPage.Height);

        private void LoadPageDraft(PageSetup page, TextPageBinding binding, bool inherits)
        {
            _sourcePageInherited = inherits;
            _loadingPageDraft = true;
            PageBindingChoice = (int)binding;
            SetPageDraftFields(page, inherits);
        }

        private void SetPageDraftFields(PageSetup page, bool inherits)
        {
            _loadingPageDraft = true;
            PageWidth = Format(page.Width);
            PageHeight = Format(page.Height);
            MarginLeft = Format(page.Left);
            MarginTop = Format(page.Top);
            MarginRight = Format(page.Right);
            MarginBottom = Format(page.Bottom);
            GutterWidth = Format(page.Gutter);
            GutterSideChoice = page.GutterOnRight ? 1 : 0;
            _inheritPageDraft = inherits;
            Notify(nameof(IsPageDraftInherited));
            _loadingPageDraft = false;
            RefreshPagePreview();
        }

        private void ChangePageMeasure(ref string field, string value, [CallerMemberName] string? name = null)
        {
            if (Set(ref field, value, name)) ChangePageDraft();
        }

        private void ChangePageDraft()
        {
            if (_loadingPageDraft) return;
            if (_inheritPageDraft)
            {
                _inheritPageDraft = false;
                Notify(nameof(IsPageDraftInherited));
            }
            RefreshPagePreview();
        }

        private void ResizeDraftPaper(string option)
        {
            if (_layout is not { } layout) return;
            var page = layout.Page;
            if (ReadMeasure(PageWidth, out double width) && ReadMeasure(PageHeight, out double height))
                page = page with { Width = width, Height = height };
            if (ResizePaper(page, option) is not { } resized) return;
            _loadingPageDraft = true;
            PageWidth = Format(resized.Width);
            PageHeight = Format(resized.Height);
            _loadingPageDraft = false;
            ChangePageDraft();
        }

        private void InheritPageDraft()
        {
            if (_document is { } document && _index > 0)
                SetPageDraftFields(document.GetSectionLayouts()[_index - 1].Page, inherits: true);
        }

        private void CommitPageSetup()
        {
            if (!_owner.TryCommitPendingInput() || _layout is null) return;
            var page = ReadPageDraft(out string error);
            if (page is null)
            {
                PageSetupError = error;
                return;
            }
            _owner.ExecuteSectionEdit(new SetTextPageSetup(_inheritPageDraft ? null : page, _anchor, DraftBinding));
        }

        private void RefreshPagePreview()
        {
            if (_loadingPageDraft) return;
            PageSetupError = "";
            if (ReadPageDraft(out _) is { } page)
            {
                _previewPage = page;
                _previewBinding = DraftBinding;
            }
            Notify(nameof(FacingPageVisibility));
            Notify(nameof(GutterSideVisibility));
            Notify(nameof(DraftLeftLabel));
            Notify(nameof(DraftRightLabel));
            Notify(nameof(LeftPageLabel));
            Notify(nameof(RightPageLabel));
            Notify(nameof(PagePreviewWidth));
            Notify(nameof(PagePreviewHeight));
            Notify(nameof(LeftPagePadding));
            Notify(nameof(RightPagePadding));
        }

        private PageSetup? ReadPageDraft(out string error)
        {
            if (!ReadMeasure(PageWidth, out double width) || !ReadMeasure(PageHeight, out double height) ||
                !ReadMeasure(MarginLeft, out double left) || !ReadMeasure(MarginTop, out double top) ||
                !ReadMeasure(MarginRight, out double right) || !ReadMeasure(MarginBottom, out double bottom) ||
                !ReadMeasure(GutterWidth, out double gutter))
            {
                error = "请输入纸张尺寸、页边距和装订线宽度，单位为磅。";
                return null;
            }
            var page = new PageSetup(width, height, left, top, right, bottom) { Gutter = gutter, GutterOnRight = GutterSideChoice == 1 };
            try { DocumentValidation.TextPage(page, DraftBinding); }
            catch (InvalidDataException invalid)
            {
                error = invalid.Message;
                return null;
            }
            error = "";
            return page;
        }

        private Thickness PreviewPadding(int number)
        {
            var page = _previewPage.ResolveMargins(_previewBinding, number);
            double scale = PagePreviewScale;
            return new(page.Left * scale, page.Top * scale, page.Right * scale, page.Bottom * scale);
        }

        private static string Format(double points) => points.ToString("G", CultureInfo.CurrentCulture);

        private static bool ReadMeasure(string value, out double points) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out points) && double.IsFinite(points);
    }
}
