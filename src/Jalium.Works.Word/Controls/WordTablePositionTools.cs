using System.Globalization;
using Jalium.UI;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public sealed partial class WordTables
{
    private sealed class TablePositionTools : Bindable
    {
        private static readonly TextTableFloatingPosition DefaultPosition = new(
            Vertical: TextTablePositionReference.Text, HorizontalAlignment: TextTablePositionAlignment.End,
            DistanceLeft: 8, DistanceTop: 4, DistanceRight: 8, DistanceBottom: 4, AllowOverlap: false);

        private readonly WordTables _owner;
        private readonly Action _opening;
        private Guid? _tableId;
        private TextTableFloatingPosition? _saved;
        private bool _open, _floating, _allowOverlap;
        private int _horizontalReference, _verticalReference, _horizontalAlignment, _verticalAlignment;
        private string _x = "", _y = "", _left = "", _top = "", _right = "", _bottom = "";

        internal TablePositionTools(WordTables owner, Action opening)
        {
            _owner = owner;
            _opening = opening;
            ToggleCommand = new(Toggle, () => _tableId is not null);
            InlineCommand = new(() => SelectMode(false), () => Editable);
            FloatCommand = new(() => SelectMode(true), () => Editable);
            ApplyCommand = new(Apply, () => Editable && TryPosition(out var position) && position != _saved);
        }

        public WorksCommand ToggleCommand { get; }
        public WorksCommand InlineCommand { get; }
        public WorksCommand FloatCommand { get; }
        public WorksCommand ApplyCommand { get; }
        public bool IsOpen => _open;
        public bool Editable => _tableId is not null && _owner.CanEdit;
        public bool ReadOnly => !Editable;
        public bool Floating => _floating;
        public bool Inline => !_floating;
        public Visibility ToolVisibility => UiState.Visible(_tableId is not null);
        public Visibility PanelVisibility => UiState.Visible(_open);
        public Visibility FieldsVisibility => UiState.Visible(_floating);
        public IReadOnlyList<string> HorizontalReferences { get; } = ["正文栏", "页边距", "页面"];
        public IReadOnlyList<string> VerticalReferences { get; } = ["锚点段落", "页边距", "页面"];
        public IReadOnlyList<string> HorizontalAlignments { get; } = ["指定偏移", "靠左", "居中", "靠右", "内侧", "外侧"];
        public IReadOnlyList<string> VerticalAlignments { get; } = ["指定偏移", "靠上", "居中", "靠下", "内侧", "外侧", "随段落"];
        public bool CanSetOffsetX => Editable && HorizontalAlignment == (int)TextTablePositionAlignment.Offset;
        public bool CanSetOffsetY => Editable && VerticalAlignment == (int)TextTablePositionAlignment.Offset;

        public int HorizontalReference
        {
            get => _horizontalReference;
            set { if (Set(ref _horizontalReference, value)) ApplyCommand.Requery(); }
        }

        public int VerticalReference
        {
            get => _verticalReference;
            set { if (Set(ref _verticalReference, value)) ApplyCommand.Requery(); }
        }

        public int HorizontalAlignment
        {
            get => _horizontalAlignment;
            set
            {
                if (!Set(ref _horizontalAlignment, value)) return;
                Notify(nameof(CanSetOffsetX));
                ApplyCommand.Requery();
            }
        }

        public int VerticalAlignment
        {
            get => _verticalAlignment;
            set
            {
                if (!Set(ref _verticalAlignment, value)) return;
                Notify(nameof(CanSetOffsetY));
                ApplyCommand.Requery();
            }
        }

        public string OffsetX
        {
            get => _x;
            set { if (Set(ref _x, value)) ApplyCommand.Requery(); }
        }

        public string OffsetY
        {
            get => _y;
            set { if (Set(ref _y, value)) ApplyCommand.Requery(); }
        }

        public string DistanceLeft
        {
            get => _left;
            set { if (Set(ref _left, value)) ApplyCommand.Requery(); }
        }

        public string DistanceTop
        {
            get => _top;
            set { if (Set(ref _top, value)) ApplyCommand.Requery(); }
        }

        public string DistanceRight
        {
            get => _right;
            set { if (Set(ref _right, value)) ApplyCommand.Requery(); }
        }

        public string DistanceBottom
        {
            get => _bottom;
            set { if (Set(ref _bottom, value)) ApplyCommand.Requery(); }
        }

        public bool AllowOverlap
        {
            get => _allowOverlap;
            set { if (Set(ref _allowOverlap, value)) ApplyCommand.Requery(); }
        }

        internal void Refresh()
        {
            var table = _owner.Current is { ParentCellId: null } body ? body : null;
            if (_tableId != table?.Id || _saved != table?.FloatingPosition)
            {
                _tableId = table?.Id;
                _saved = table?.FloatingPosition;
                LoadPosition();
            }
            if (_tableId is null) Close();
            Notify(nameof(ToolVisibility));
            Notify(nameof(Editable));
            Notify(nameof(ReadOnly));
            Notify(nameof(CanSetOffsetX));
            Notify(nameof(CanSetOffsetY));
            ToggleCommand.Requery();
            InlineCommand.Requery();
            FloatCommand.Requery();
            ApplyCommand.Requery();
        }

        internal void Close()
        {
            if (!_open) return;
            _open = false;
            Notify(nameof(IsOpen));
            Notify(nameof(PanelVisibility));
        }

        private void Toggle()
        {
            if (_open)
            {
                Close();
                return;
            }
            _opening();
            LoadPosition();
            _open = true;
            Notify(nameof(IsOpen));
            Notify(nameof(PanelVisibility));
        }

        private void LoadPosition()
        {
            var position = _saved ?? DefaultPosition;
            HorizontalReference = (int)position.Horizontal;
            VerticalReference = (int)position.Vertical;
            HorizontalAlignment = (int)position.HorizontalAlignment;
            VerticalAlignment = (int)position.VerticalAlignment;
            OffsetX = Format(position.X);
            OffsetY = Format(position.Y);
            DistanceLeft = Format(position.DistanceLeft);
            DistanceTop = Format(position.DistanceTop);
            DistanceRight = Format(position.DistanceRight);
            DistanceBottom = Format(position.DistanceBottom);
            AllowOverlap = position.AllowOverlap;
            SelectMode(_saved is not null);
        }

        private void SelectMode(bool floating)
        {
            if (!Set(ref _floating, floating, nameof(Floating))) return;
            Notify(nameof(Inline));
            Notify(nameof(FieldsVisibility));
            ApplyCommand.Requery();
        }

        private bool TryPosition(out TextTableFloatingPosition? position)
        {
            position = null;
            if (!_floating) return true;
            double x = 0, y = 0;
            if (HorizontalAlignment == 0 && !TryOffset(OffsetX, out x) ||
                VerticalAlignment == 0 && !TryOffset(OffsetY, out y) ||
                !TryPoints(DistanceLeft, out var left) || !TryPoints(DistanceTop, out var top) ||
                !TryPoints(DistanceRight, out var right) || !TryPoints(DistanceBottom, out var bottom))
                return false;
            position = new(_saved?.AnchorParagraphId, (TextTablePositionReference)HorizontalReference,
                (TextTablePositionReference)VerticalReference, x, y, (TextTablePositionAlignment)HorizontalAlignment,
                (TextTablePositionAlignment)VerticalAlignment, left, top, right, bottom, AllowOverlap);
            return position.IsValid;
        }

        private void Apply()
        {
            if (Editable && TryPosition(out var position) && position != _saved)
                _owner.Apply(table => table with { FloatingPosition = position });
        }

        private static string Format(double value) => value.ToString("0.########", CultureInfo.CurrentCulture);

        private static bool TryOffset(string value, out double points) =>
            (double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out points) ||
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out points)) &&
            points is >= -14_400 and <= 14_400;
    }
}
