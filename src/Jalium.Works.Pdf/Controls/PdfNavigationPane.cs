using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using Jalium.UI;
using Jalium.UI.Controls;

namespace Jalium.Works.Pdf;

/// <summary>A template-driven panel for the current PDF outline and named destinations.</summary>
public class PdfNavigationPane : Control
{
    private readonly NavigationTools _tools;

    static PdfNavigationPane() =>
        DefaultStyleKeyProperty.OverrideMetadata(typeof(PdfNavigationPane), new FrameworkPropertyMetadata(typeof(PdfNavigationPane)));

    private static readonly DependencyPropertyKey TemplateStatePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(TemplateState), typeof(object), typeof(PdfNavigationPane), new PropertyMetadata(null));
    public static readonly DependencyProperty TemplateStateProperty = TemplateStatePropertyKey.DependencyProperty;
    public object TemplateState => _tools;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NavigationTools))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NavigationRow))]
    public PdfNavigationPane()
    {
        _tools = new NavigationTools(this);
        SetValue(TemplateStatePropertyKey, _tools);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_NavigationSurface") is FrameworkElement surface)
            surface.DataContext = _tools;
    }

    internal event EventHandler? Dismissed;
    internal event EventHandler<PdfPageDestination>? DestinationRequested;

    internal void ShowStatus(string status) => _tools.SetResult(null, status);
    internal void ShowNavigation(PdfNavigation navigation) => _tools.SetResult(navigation,
        navigation.Outline.IsEmpty && navigation.NamedDestinations.IsEmpty ? "此 PDF 没有书签或命名目的地。" : "");
    internal void SetActivePage(int pageNumber) => _tools.SetActivePage(pageNumber);

    private sealed class NavigationTools : Bindable
    {
        private readonly PdfNavigationPane _owner;
        private PdfNavigation? _result;
        private ImmutableArray<NavigationRow> _roots = [], _outlineRows = [], _namedRows = [];
        private string _status = "";
        private int _activePage;

        internal NavigationTools(PdfNavigationPane owner)
        {
            _owner = owner;
            CloseCommand = new(() => owner.Dismissed?.Invoke(owner, EventArgs.Empty));
        }

        public WorksCommand CloseCommand { get; }
        public ImmutableArray<NavigationRow> OutlineRows => _outlineRows;
        public ImmutableArray<NavigationRow> NamedRows => _namedRows;
        public string Status => _status;
        public Visibility OutlineVisibility => UiState.Visible(!_outlineRows.IsEmpty);
        public Visibility NamedVisibility => UiState.Visible(!_namedRows.IsEmpty);
        public Visibility StatusVisibility => UiState.Visible(_status.Length > 0);

        internal void SetResult(PdfNavigation? result, string status)
        {
            if (!ReferenceEquals(result, _result))
            {
                _result = result;
                _roots = result is null ? [] : result.Outline.Select(entry => OutlineRow(entry, 0, result)).ToImmutableArray();
                _namedRows = result is null ? [] : result.NamedDestinations.Select(item =>
                    new NavigationRow(item.Name, item.Destination, 0, false, [],
                        () => Jump(result, item.Destination), RefreshOutline)).ToImmutableArray();
                Notify(nameof(NamedRows));
                Notify(nameof(NamedVisibility));
                RefreshOutline();
            }
            if (Set(ref _status, status, nameof(Status))) Notify(nameof(StatusVisibility));
            SetActivePage(_activePage);
        }

        private NavigationRow OutlineRow(PdfOutlineEntry entry, int depth, PdfNavigation origin) => new(entry.Title,
            entry.Destination, depth, entry.InitiallyExpanded,
            entry.Children.Select(child => OutlineRow(child, depth + 1, origin)).ToImmutableArray(),
            () => Jump(origin, entry.Destination), RefreshOutline);

        private void Jump(PdfNavigation origin, PdfPageDestination? destination)
        {
            if (ReferenceEquals(origin, _result) && destination is not null)
                _owner.DestinationRequested?.Invoke(_owner, destination);
        }

        private void RefreshOutline()
        {
            var rows = ImmutableArray.CreateBuilder<NavigationRow>();
            Append(_roots);
            _outlineRows = rows.ToImmutable();
            foreach (var row in _outlineRows) row.SetActivePage(_activePage);
            Notify(nameof(OutlineRows));
            Notify(nameof(OutlineVisibility));

            void Append(ImmutableArray<NavigationRow> children)
            {
                foreach (var row in children)
                {
                    rows.Add(row);
                    if (row.Expanded) Append(row.Children);
                }
            }
        }

        internal void SetActivePage(int pageNumber)
        {
            _activePage = pageNumber;
            foreach (var row in _outlineRows) row.SetActivePage(pageNumber);
            foreach (var row in _namedRows) row.SetActivePage(pageNumber);
        }
    }

    private sealed class NavigationRow : Bindable
    {
        private readonly PdfPageDestination? _destination;
        private bool _isActive;
        internal bool Expanded { get; private set; }
        internal ImmutableArray<NavigationRow> Children { get; }

        internal NavigationRow(string title, PdfPageDestination? destination, int depth, bool expanded,
            ImmutableArray<NavigationRow> children, Action jump, Action refresh)
        {
            Title = title;
            _destination = destination;
            Expanded = expanded;
            Children = children;
            Indent = new Thickness(Math.Min(depth, 8) * 11, 0, 0, 0);
            OpenCommand = new(jump, () => destination is not null);
            ExpandCommand = new(() =>
            {
                Expanded = !Expanded;
                Notify(nameof(DisclosureGlyph));
                Notify(nameof(DisclosureLabel));
                refresh();
            }, () => !Children.IsEmpty);
        }

        public string Title { get; }
        public string PageLabel => _destination?.PageNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        public Thickness Indent { get; }
        public string DisclosureGlyph => Expanded ? "\uE70D" : "\uE76C";
        public string DisclosureLabel => Expanded ? $"折叠 {Title}" : $"展开 {Title}";
        public Visibility DisclosureVisibility => Children.IsEmpty ? Visibility.Hidden : Visibility.Visible;
        public Visibility ActiveVisibility => UiState.Visible(_isActive);
        public WorksCommand ExpandCommand { get; }
        public WorksCommand OpenCommand { get; }

        internal void SetActivePage(int pageNumber) =>
            Set(ref _isActive, _destination?.PageNumber == pageNumber, nameof(ActiveVisibility));
    }
}
