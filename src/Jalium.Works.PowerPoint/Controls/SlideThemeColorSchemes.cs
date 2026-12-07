using Jalium.UI;
using Jalium.UI.Media;
using Jalium.Works.Engine;

namespace Jalium.Works.PowerPoint;

public partial class PowerPointEditor
{
    private sealed partial class DesignTools
    {
        internal sealed class ColorSchemeTools : Bindable
        {
            private static readonly string[] PreviewRoles = ["bg1", "tx1", "accent1", "accent2", "accent3", "accent4", "accent5", "accent6"];
            private readonly DesignTools _design;
            private SlideThemeDesign? _theme;
            private IReadOnlyDictionary<string, string>? _masterMap;
            private int _selectedIndex = -1;
            private bool _open, _applyColorMap;
            private string _schemeName = "";

            internal ColorSchemeTools(DesignTools design)
            {
                _design = design;
                Toggle = new(() => Open = !Open);
                Apply = new(Activate, CanActivate);
                Save = new(SaveCurrent, () => Open && _design.CanEdit && _theme is { } theme &&
                    theme.ColorSchemes.Length < SlideThemeColorScheme.MaximumCount && !string.IsNullOrWhiteSpace(SchemeName));
                Remove = new(RemoveSelected, () => Open && _design.CanEdit && Selected is not null);
            }

            public WorksCommand Toggle { get; }
            public WorksCommand Apply { get; }
            public WorksCommand Save { get; }
            public WorksCommand Remove { get; }

            public bool Open
            {
                get => _open;
                private set
                {
                    if (!Set(ref _open, value)) return;
                    Notify(nameof(PanelVisibility));
                    Requery();
                }
            }
            public Visibility PanelVisibility => UiState.Visible(Open);
            public Visibility SchemesVisibility => UiState.Visible(Names.Length != 0);
            public Visibility ColorMapVisibility => UiState.Visible(Selected?.ColorMap is not null);
            public bool IsReadOnly => !_design.CanEdit;
            public string CurrentName => _theme?.CurrentColorSchemeName ?? "";
            public string[] Names { get; private set; } = [];
            public Brush[] CurrentSwatches { get; private set; } = [];
            public Brush[] SelectedSwatches { get; private set; } = [];

            public int SelectedIndex
            {
                get => _selectedIndex;
                set
                {
                    if ((uint)value >= (uint)Names.Length || !Set(ref _selectedIndex, value)) return;
                    LoadSelected();
                }
            }

            public bool ApplyColorMap
            {
                get => _applyColorMap;
                set
                {
                    if (!Set(ref _applyColorMap, value)) return;
                    UpdateSelectedSwatches();
                    Apply.Requery();
                }
            }

            public string SchemeName
            {
                get => _schemeName;
                set { if (Set(ref _schemeName, value ?? "")) Save.Requery(); }
            }

            private SlideThemeColorScheme? Selected => _theme is { } theme && (uint)SelectedIndex < (uint)theme.ColorSchemes.Length
                ? theme.ColorSchemes[SelectedIndex] : null;

            internal void Refresh()
            {
                Notify(nameof(IsReadOnly));
                var theme = _design.Theme;
                var map = _design.Master?.ColorMap ?? SlideDesignProjection.DefaultColorMap;
                if (!ReferenceEquals(_theme, theme) || !ReferenceEquals(_masterMap, map))
                {
                    var priorId = _theme?.Id;
                    _theme = theme;
                    _masterMap = map;
                    Names = theme?.ColorSchemes.Select(scheme => scheme.Name).ToArray() ?? [];
                    CurrentSwatches = theme is not null ? Swatches(theme.Colors, map) : [];
                    _selectedIndex = Names.Length == 0 ? -1 : priorId == theme?.Id ? Math.Clamp(_selectedIndex, 0, Names.Length - 1) : 0;
                    if (priorId != theme?.Id)
                    {
                        SchemeName = "";
                        ApplyColorMap = false;
                    }
                    Notify(nameof(Names)); Notify(nameof(CurrentName)); Notify(nameof(CurrentSwatches));
                    Notify(nameof(SelectedIndex)); Notify(nameof(SchemesVisibility));
                    LoadSelected();
                }
                Requery();
            }

            internal void Close() => Open = false;

            private void LoadSelected()
            {
                if (Selected?.ColorMap is null) ApplyColorMap = false;
                UpdateSelectedSwatches();
                Notify(nameof(ColorMapVisibility));
                Requery();
            }

            private void UpdateSelectedSwatches()
            {
                SelectedSwatches = Selected is { } scheme ? Swatches(scheme.Colors,
                    (ApplyColorMap ? scheme.ColorMap : null) ?? _masterMap ?? SlideDesignProjection.DefaultColorMap) : [];
                Notify(nameof(SelectedSwatches));
            }

            private bool CanActivate() => Open && _design.CanEdit && _design._design is { } design && _theme is { } theme &&
                Selected is { } scheme && (!PowerPointSdk.HasColorScheme(theme, scheme) ||
                    ApplyColorMap && PowerPointSdk.NeedsColorMap(design, theme.Id, scheme));

            private void Activate()
            {
                if (!_design._owner.TryCommitInput() || !CanActivate() ||
                    _design._design is not { } design || _theme is not { } theme || Selected is not { } scheme) return;
                var revised = PowerPointSdk.ApplyColorScheme(design, theme, scheme, ApplyColorMap);
                _design.Run(new SetPresentationDesign(revised), $"已应用配色「{scheme.Name}」。");
            }

            private void SaveCurrent()
            {
                if (!_design._owner.TryCommitInput() || _design._design is not { } design || _theme is not { } theme ||
                    theme.ColorSchemes.Length == SlideThemeColorScheme.MaximumCount) return;
                string name = SchemeName.Trim();
                if (name.Length is 0 or > 256 || name.Any(char.IsControl))
                {
                    _design.Status = "请输入有效的配色方案名称。";
                    return;
                }
                var map = _design.Master?.ColorMap ?? SlideDesignProjection.DefaultColorMap;
                var scheme = new SlideThemeColorScheme(name, theme.Colors, map);
                int index = DocumentValidation.IndexOf(theme.ColorSchemes, saved => saved.SameAs(scheme));
                if (index < 0)
                {
                    var changed = theme with { ColorSchemes = theme.ColorSchemes.Add(scheme) };
                    _design.Run(new SetPresentationDesign(design with { Themes = design.Themes.Replace(theme, changed) }),
                        $"已保存配色方案「{name}」。");
                    if (!ReferenceEquals(_theme, changed)) return;
                    index = changed.ColorSchemes.Length - 1;
                }
                SelectedIndex = index;
                SchemeName = "";
            }

            private void RemoveSelected()
            {
                if (!_design._owner.TryCommitInput() || _design._design is not { } design || _theme is not { } theme || Selected is null) return;
                var changed = theme with { ColorSchemes = theme.ColorSchemes.RemoveAt(SelectedIndex) };
                _design.Run(new SetPresentationDesign(design with { Themes = design.Themes.Replace(theme, changed) }),
                    "已移除备用配色方案。");
            }

            private void Requery()
            {
                Apply.Requery();
                Save.Requery();
                Remove.Requery();
            }

            private static Brush[] Swatches(IReadOnlyDictionary<string, string> palette, IReadOnlyDictionary<string, string> map) =>
                PreviewRoles.Select(role => UiState.Brush(palette[map[role]])).ToArray();
        }
    }
}
