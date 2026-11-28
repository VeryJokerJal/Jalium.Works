using System.Collections.ObjectModel;
using System.Globalization;
using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.Word;

public sealed partial class WordTables
{
    private sealed class TableStyleTools : Bindable
    {
        private static readonly TextTable Sample = new(Guid.Empty, null, [42, 58],
            [TextTableRow.Create(2) with { Header = true }, TextTableRow.Create(2), TextTableRow.Create(2)]);
        private readonly WordTables _owner;
        private readonly Action _closeLayout;
        private TextTableStyleSheet? _styleSheet;
        private bool _hasChoices;
        private bool _open;
        private string _fillText = "";
        private string? _currentFill;

        internal TableStyleTools(WordTables owner, Action closeLayout)
        {
            _owner = owner;
            _closeLayout = closeLayout;
            ToggleCommand = new(Toggle, () => owner.Current is not null);
            ApplyFillCommand = new(() => Shade(ColorInput()), () => CanEditCells && ColorInput() is not null);
            InheritFillCommand = new(() => Shade(null), () => CanEditCells);
            ClearFillCommand = new(() => Shade(TextTableStyleResolver.AutoFill), () => CanEditCells);
            Options =
            [
                Option(TextTableLook.FirstRow, "首行"),
                Option(TextTableLook.LastRow, "末行"),
                Option(TextTableLook.FirstColumn, "首列"),
                Option(TextTableLook.LastColumn, "末列"),
                Option(TextTableLook.BandedRows, "带状行"),
                Option(TextTableLook.BandedColumns, "带状列")
            ];
        }

        public bool IsOpen => _open;
        public Visibility Visibility => UiState.Visible(IsOpen);
        public bool ReadOnly => !CanEditCells;
        public string FillText
        {
            get => _fillText;
            set { if (Set(ref _fillText, value ?? "")) ApplyFillCommand.Requery(); }
        }
        public Brush Swatch => FillBrush(_currentFill);
        public ObservableCollection<TableStyleChoice> Choices { get; } = [];
        public TableLookOption[] Options { get; }
        public WorksCommand ToggleCommand { get; }
        public WorksCommand ApplyFillCommand { get; }
        public WorksCommand InheritFillCommand { get; }
        public WorksCommand ClearFillCommand { get; }

        private bool CanEdit => _owner.CanEdit && _owner.Current is not null;
        private bool CanEditCells => CanEdit && _owner._grid is not null;
        private bool CanChangeLook => CanEdit && (_owner.Current?.Design?.StyleId is not null || _styleSheet?.DefaultStyleId is not null);
        private TextTableLook Look => _owner.Current?.Design?.Look ?? TextTableStyleResolver.DefaultLook;

        internal void Close() => SetOpen(false);

        internal void Refresh()
        {
            ToggleCommand.Requery();
            if (!IsOpen) return;
            if (_owner.Current is not { } table || _owner._document is not { } document)
            {
                Close();
                return;
            }
            if (!_hasChoices || _styleSheet != document.TableStyles)
            {
                _hasChoices = true;
                _styleSheet = document.TableStyles;
                RefreshChoices();
            }
            string? id = table.Design?.StyleId;
            var definition = _styleSheet?.Styles.FirstOrDefault(style => style.Id == id);
            foreach (var choice in Choices)
            {
                choice.IsCurrent = choice.Preset is { } preset
                    ? definition is not null && WordTableStyling.MatchesPreset(definition, (int)preset)
                    : choice.StyleId == id;
                choice.SelectCommand.Requery();
            }
            foreach (var option in Options)
            {
                option.IsCurrent = Look.HasFlag(option.Flag);
                option.Command.Requery();
            }
            if (_owner._grid is { } grid && grid.Anchor.Row < table.Rows.Length && grid.Anchor.Column < table.ColumnWidths.Length)
            {
                var slot = new TextTableGrid(table).Resolve(grid.Anchor);
                FillText = slot.Cell.Fill is { } fill && fill != TextTableStyleResolver.AutoFill ? fill : "";
                _currentFill = new TextTableStyleResolver(document.TableStyles).ForTable(table).Resolve(slot).Fill;
            }
            Notify(nameof(Swatch));
            Notify(nameof(ReadOnly));
            ApplyFillCommand.Requery();
            InheritFillCommand.Requery();
            ClearFillCommand.Requery();
        }

        private void Toggle()
        {
            if (!IsOpen) _closeLayout();
            SetOpen(!IsOpen);
        }

        private void SetOpen(bool open)
        {
            if (!Set(ref _open, open, nameof(IsOpen))) return;
            if (open) Refresh();
            Notify(nameof(Visibility));
        }

        private void RefreshChoices()
        {
            Choices.Clear();
            var styles = new TextTableStyleResolver(_styleSheet);
            AddChoice(null, "文档默认", null, styles);
            for (int index = 0; index < WordTableStyling.Presets.Length; index++)
            {
                var preset = WordTableStyling.Presets[index];
                AddChoice(preset.Id, preset.Name, (WordTableStylePreset)index, new(new([preset])));
            }
            if (_styleSheet is not { } sheet) return;
            foreach (var style in sheet.Styles)
                if (!Enumerable.Range(0, WordTableStyling.Presets.Length).Any(index => WordTableStyling.MatchesPreset(style, index)))
                    AddChoice(style.Id, style.Name, null, styles);
        }

        private void AddChoice(string? id, string name, WordTableStylePreset? preset, TextTableStyleResolver styles)
        {
            var sample = Sample with { Design = new(id, WordTableStyling.PresetLook) };
            var grid = new TextTableGrid(sample);
            var appearance = styles.ForTable(sample);
            Brush header = FillBrush(appearance.Resolve(grid.Resolve(new(0, 0))).Fill);
            Brush band = FillBrush(appearance.Resolve(grid.Resolve(new(1, 0))).Fill);
            Brush body = FillBrush(appearance.Resolve(grid.Resolve(new(2, 0))).Fill);
            Choices.Add(new(id, name, preset, header, band, body, new(() => ApplyStyle(id, preset), () => CanEdit)));
        }

        private void ApplyStyle(string? id, WordTableStylePreset? preset)
        {
            if (preset is { } palette && _owner.Current is { } table) _owner._editor?.ApplyTableStylePreset(table.Id, palette);
            else _owner.Apply(value => WordTableStyling.ChangeDesign(value,
                design => design with { StyleId = id, Look = id is null ? design.Look : design.Look ?? WordTableStyling.PresetLook }));
        }

        private TableLookOption Option(TextTableLook flag, string label) => new(flag, label, new(() =>
            _owner.Apply(table => WordTableStyling.ChangeDesign(table, design => design with { Look = Look ^ flag })), () => CanChangeLook));

        private void Shade(string? color)
        {
            if (_owner._grid is { } grid) _owner.Apply(table => WordTableStyling.SetShading(table, grid.Selection, color));
        }

        private string? ColorInput()
        {
            string color = FillText.Trim();
            if (color.Length == 6) color = "#" + color;
            return color.StartsWith('#') && TextTableStyleResolver.ValidFill(color) ? color.ToUpperInvariant() : null;
        }

        private static Brush FillBrush(string? color)
        {
            if (color is { Length: 7 } && color[0] == '#' &&
                uint.TryParse(color.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
                return new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            return color == TextTableStyleResolver.AutoFill ? Brushes.Transparent : Brushes.White;
        }
    }

    private sealed class TableStyleChoice(string? id, string name, WordTableStylePreset? preset, Brush header,
        Brush band, Brush body, WorksCommand select) : Bindable
    {
        private bool _current;
        internal string? StyleId { get; } = id;
        internal WordTableStylePreset? Preset { get; } = preset;
        public string Name { get; } = name;
        public Brush HeaderBrush { get; } = header;
        public Brush BandBrush { get; } = band;
        public Brush BodyBrush { get; } = body;
        public WorksCommand SelectCommand { get; } = select;
        public bool IsCurrent { get => _current; set => Set(ref _current, value); }
    }

    private sealed class TableLookOption(TextTableLook flag, string label, WorksCommand command) : Bindable
    {
        private bool _current;
        internal TextTableLook Flag { get; } = flag;
        public string Label { get; } = label;
        public WorksCommand Command { get; } = command;
        public bool IsCurrent { get => _current; set => Set(ref _current, value); }
    }
}
