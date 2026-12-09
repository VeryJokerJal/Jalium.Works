using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public partial class WordEditor
{
    private sealed partial class SectionTools
    {
        private bool _numberLines;
        private int _lineRestart, _gridMode;
        private string _firstLine = "1", _lineInterval = "1", _lineDistance = "", _linePitch = "18", _gridSpacing = "0";

        public WorksCommand ApplyTypography { get; }
        public WorksCommand ParagraphTypography { get; }

        public bool NumberLines
        {
            get => _numberLines;
            set { if (Set(ref _numberLines, value)) Notify(nameof(LineNumberVisibility)); }
        }
        public Visibility LineNumberVisibility => UiState.Visible(NumberLines);
        public int LineRestart { get => _lineRestart; set => Set(ref _lineRestart, value); }
        public string FirstLine { get => _firstLine; set => Set(ref _firstLine, value); }
        public string LineInterval { get => _lineInterval; set => Set(ref _lineInterval, value); }
        public string LineDistance { get => _lineDistance; set => Set(ref _lineDistance, value); }

        public int GridMode
        {
            get => _gridMode;
            set
            {
                if (!Set(ref _gridMode, value)) return;
                Notify(nameof(LinePitchVisibility));
                Notify(nameof(CharacterPitchVisibility));
            }
        }
        public Visibility LinePitchVisibility => UiState.Visible(GridMode is 1 or 2);
        public Visibility CharacterPitchVisibility => UiState.Visible(GridMode is 2 or 3);
        public string LinePitch { get => _linePitch; set => Set(ref _linePitch, value); }
        public string GridSpacing { get => _gridSpacing; set => Set(ref _gridSpacing, value); }

        private void PopulateTypography(TextSectionLayout layout)
        {
            var numbers = layout.LineNumbering;
            NumberLines = numbers is not null;
            LineRestart = (int)(numbers?.Restart ?? TextLineNumberRestart.Page);
            FirstLine = (numbers?.Start ?? 1).ToString(CultureInfo.CurrentCulture);
            LineInterval = (numbers?.CountBy ?? 1).ToString(CultureInfo.CurrentCulture);
            LineDistance = numbers?.Distance is { } distance ? Measure(distance) : "";
            var grid = layout.DocumentGrid;
            GridMode = grid is null ? 0 : (int)grid.Mode + 1;
            LinePitch = grid is null ? "18" : grid.LinePitch is { } pitch ? Measure(pitch) : "";
            GridSpacing = Measure(grid?.CharacterPitchDelta ?? 0);
        }

        private void ApplyTypographySettings()
        {
            TextLineNumbering? numbering = null;
            TextDocumentGrid? grid = null;
            if (NumberLines)
            {
                if (!int.TryParse(FirstLine, CultureInfo.CurrentCulture, out int first) ||
                    !int.TryParse(LineInterval, CultureInfo.CurrentCulture, out int every) ||
                    !TryOptionalMeasure(LineDistance, out double? distance))
                {
                    _owner.Report?.Invoke("请输入整数行号和标注间隔。距正文可留空，或输入磅数。");
                    return;
                }
                numbering = new(first, every, distance, (TextLineNumberRestart)LineRestart);
            }
            if (GridMode > 0)
            {
                double? pitch = null;
                double delta = 0;
                if (GridMode is 1 or 2 && !TryOptionalMeasure(LinePitch, out pitch) || GridMode is 2 or 3 && !TryMeasure(GridSpacing, out delta))
                {
                    _owner.Report?.Invoke("请用磅填写网格行距和字距调整量。");
                    return;
                }
                grid = new((TextDocumentGridMode)(GridMode - 1), pitch, delta);
            }
            _owner.ExecuteSectionEdit(new SetTextSectionTypography(numbering, grid, _anchor));
        }

        private void ApplyParagraphTypography(string option)
        {
            _owner.CommitPendingInput();
            if (CaretParagraph() is not { } id || _document?.Paragraphs.FirstOrDefault(item => item.Id == id) is not { } paragraph)
            {
                _owner.Report?.Invoke("请在正文中放置光标后设置当前段落。");
                return;
            }

            var snap = paragraph.Typography?.SnapToGrid;
            bool suppress = paragraph.SuppressLineNumbering;
            switch (option)
            {
                case "Suppress": suppress = !suppress; break;
                case "Snap": snap = snap == false ? null : false; break;
            }
            if (_owner.Execute(new SetTextParagraphGrid(id, suppress, snap)))
                _owner.Report?.Invoke(option == "Suppress" ? suppress ? "当前段落已跳过行号。" : "当前段落已恢复行号。"
                    : snap == false ? "当前段落已关闭网格对齐。" : "当前段落已恢复本节网格对齐。");
        }

        private static bool TryOptionalMeasure(string text, out double? result)
        {
            result = null;
            if (string.IsNullOrWhiteSpace(text)) return true;
            if (!TryMeasure(text, out var points)) return false;
            result = points;
            return true;
        }
    }
}
