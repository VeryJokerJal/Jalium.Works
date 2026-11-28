using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;
using static Jalium.Works.Engine.TextTableBorderEdges;
using static Jalium.Works.Engine.TextTableBorderStyle;

namespace Jalium.Works.Word;

public sealed partial class WordTables
{
    private sealed class TableBorderTools : Bindable
    {
        private static readonly TextTableBorderStyle[] LineStyles =
            [TextTableBorderStyle.Single, TextTableBorderStyle.Double, Dotted, Dashed, DotDash, DotDotDash, Triple, Wave];
        private readonly WordTables _owner;
        private readonly Action _closeOtherTools;
        private bool _open;
        private int _lineStyle;
        private string _size = "1.25", _color = "#2D506D";

        internal TableBorderTools(WordTables owner, Action closeOtherTools)
        {
            _owner = owner;
            _closeOtherTools = closeOtherTools;
            ToggleCommand = new(Toggle, () => owner.Current is not null);
            OutlineCommand = ApplyCommand(Outline);
            InsideCommand = ApplyCommand(Inside);
            HorizontalCommand = ApplyCommand(InsideHorizontal);
            VerticalCommand = ApplyCommand(InsideVertical);
            GridCommand = ApplyCommand(Grid);
            TopCommand = ApplyCommand(Top);
            BottomCommand = ApplyCommand(Bottom);
            LeftCommand = ApplyCommand(Left);
            RightCommand = ApplyCommand(Right);
            DownCommand = ApplyCommand(DiagonalDown);
            UpCommand = ApplyCommand(DiagonalUp);
            RemoveCommand = new(() => Apply(All, TextTableBorder.Nil), () => CanEdit);
            InheritCommand = new(() => Apply(All, null), () => CanEdit);
        }

        public WorksCommand ToggleCommand { get; }
        public WorksCommand OutlineCommand { get; }
        public WorksCommand InsideCommand { get; }
        public WorksCommand HorizontalCommand { get; }
        public WorksCommand VerticalCommand { get; }
        public WorksCommand GridCommand { get; }
        public WorksCommand TopCommand { get; }
        public WorksCommand BottomCommand { get; }
        public WorksCommand LeftCommand { get; }
        public WorksCommand RightCommand { get; }
        public WorksCommand DownCommand { get; }
        public WorksCommand UpCommand { get; }
        public WorksCommand RemoveCommand { get; }
        public WorksCommand InheritCommand { get; }
        public string[] LineLabels { get; } = ["实线", "双线", "点线", "虚线", "点划线", "双点划线", "三线", "波浪线"];
        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public bool CanEdit => _owner.CanEdit && _owner.Current is not null && _owner._grid is not null;
        public bool ReadOnly => !CanEdit;
        public Brush Swatch => UiState.Brush(TryColor(out var rgb) ? rgb ?? "#000000" : "#C7D6CB");

        public int LineStyle
        {
            get => _lineStyle;
            set { if (Set(ref _lineStyle, value)) Requery(); }
        }

        public string Points
        {
            get => _size;
            set { if (Set(ref _size, value ?? "")) Requery(); }
        }

        public string Rgb
        {
            get => _color;
            set
            {
                if (!Set(ref _color, value ?? "")) return;
                Notify(nameof(Swatch));
                Requery();
            }
        }

        internal void Close() => SetOpen(false);

        internal void Refresh()
        {
            ToggleCommand.Requery();
            if (!IsOpen) return;
            if (_owner.Current is null)
            {
                Close();
                return;
            }
            Notify(nameof(CanEdit));
            Notify(nameof(ReadOnly));
            Requery();
        }

        private void Toggle()
        {
            if (!IsOpen) _closeOtherTools();
            SetOpen(!IsOpen);
        }

        private void SetOpen(bool open)
        {
            if (!Set(ref _open, open, nameof(IsOpen))) return;
            if (open) Refresh();
            Notify(nameof(Visibility));
        }

        private WorksCommand ApplyCommand(TextTableBorderEdges edges) => new(() =>
        {
            if (ReadBorder() is { } border) Apply(edges, border);
        }, () => CanEdit && ((edges & Outline) != 0 || (edges & Inside) == 0 || HasInterior(edges)) && ReadBorder() is not null);

        private bool HasInterior(TextTableBorderEdges edges) =>
            _owner._grid is { Selection: var cells } && _owner.SelectedCellCount > _owner.ActiveMergeCount &&
            (edges.HasFlag(InsideHorizontal) && cells.Top != cells.Bottom || edges.HasFlag(InsideVertical) && cells.Left != cells.Right);

        private void Apply(TextTableBorderEdges edges, TextTableBorder? border)
        {
            if (_owner._grid is not { } grid) return;
            _owner.Commit();
            _owner.Apply(table => WordTableBorderEditing.SetCells(table, grid.Selection, edges, border));
        }

        private TextTableBorder? ReadBorder() =>
            (uint)LineStyle < (uint)LineStyles.Length && TryPoints(Points, out double points) && points is >= .25 and <= 12 &&
            TryColor(out var color)
                ? new(LineStyles[LineStyle], (int)Math.Round(points * 8, MidpointRounding.AwayFromZero), color) : null;

        private bool TryColor(out string? color)
        {
            string input = Rgb.Trim();
            color = input.Length == 0 ? null : (input.Length == 6 ? "#" + input : input).ToUpperInvariant();
            return TextTableStyleResolver.ValidFill(color) && color != TextTableStyleResolver.AutoFill;
        }

        private void Requery()
        {
            OutlineCommand.Requery(); InsideCommand.Requery(); GridCommand.Requery();
            HorizontalCommand.Requery(); VerticalCommand.Requery();
            TopCommand.Requery(); BottomCommand.Requery(); LeftCommand.Requery(); RightCommand.Requery();
            DownCommand.Requery(); UpCommand.Requery(); RemoveCommand.Requery(); InheritCommand.Requery();
        }
    }
}
