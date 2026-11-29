using System.Collections.Immutable;
using Jalium.UI;
using Jalium.UI.Automation;
using Jalium.UI.Automation.Peers;
using Jalium.UI.Controls;
using Jalium.UI.Media;

namespace Jalium.Works.Pdf;

/// <summary>Arranges the reader's link controls over the visible page.</summary>
public sealed class PdfPageLinksPanel : Panel
{
    internal void SetLinks(ImmutableArray<PdfPageLink> links, RoutedEventHandler activate)
    {
        foreach (var child in Children.OfType<PdfPageLinkButton>())
            child.Click -= activate;
        Children.Clear();
        foreach (var link in links)
        {
            var button = new PdfPageLinkButton();
            button.SetLink(link);
            button.Click += activate;
            Children.Add(button);
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (UIElement child in Children)
            child.Measure(availableSize);
        return new Size();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var button in Children.OfType<PdfPageLinkButton>())
        {
            var box = button.PageBounds;
            button.Arrange(new Rect(box.Left * finalSize.Width, box.Top * finalSize.Height,
                (box.Right - box.Left) * finalSize.Width, (box.Bottom - box.Top) * finalSize.Height));
        }
        return finalSize;
    }
}

/// <summary>A PDF link with a single focus target across all of its activation areas.</summary>
public sealed class PdfPageLinkButton : Button
{
    public static readonly DependencyProperty LinkGeometryProperty = DependencyProperty.Register(
        nameof(LinkGeometry), typeof(Geometry), typeof(PdfPageLinkButton), new PropertyMetadata(null));

    static PdfPageLinkButton() => DefaultStyleKeyProperty.OverrideMetadata(typeof(PdfPageLinkButton),
        new FrameworkPropertyMetadata(typeof(PdfPageLinkButton)));

    public PdfPageLinkButton() => GotKeyboardFocus += (_, _) =>
    {
        if (Link is { } link && !IsMouseOver)
        {
            var first = link.Regions[0].Bounds;
            var topLeft = ToLocal(first.Left, first.Top);
            var bottomRight = ToLocal(first.Right, first.Bottom);
            BringIntoView(new Rect(topLeft, bottomRight));
        }
    };

    public Geometry? LinkGeometry
    {
        get => (Geometry?)GetValue(LinkGeometryProperty);
        set => SetValue(LinkGeometryProperty, value);
    }

    internal PdfPageLink? Link { get; private set; }
    internal PdfAnnotationBox PageBounds { get; private set; }

    internal void SetLink(PdfPageLink link)
    {
        Link = link;
        var boxes = link.Regions.Select(region => region.Bounds).ToArray();
        PageBounds = new(boxes.Min(box => box.Left), boxes.Min(box => box.Top),
            boxes.Max(box => box.Right), boxes.Max(box => box.Bottom));
        string target = link.ExternalUri?.AbsoluteUri ?? $"转到第 {link.Destination!.PageNumber} 页";
        AutomationProperties.SetName(this, link.Label);
        if (target != link.Label) AutomationProperties.SetHelpText(this, target);
        ToolTip = target;
        var drawing = new PathGeometry(link.Regions.Select(region => new PathFigure(Offset(region.Points[0]),
            region.Points.Skip(1).Select(point => new LineSegment(Offset(point))), isClosed: true)), FillRule.Nonzero, null);
        drawing.Freeze();
        LinkGeometry = drawing;

        Point Offset(PdfAnnotationPoint point) => new(point.X - PageBounds.Left, point.Y - PageBounds.Top);
    }

    private Point ToLocal(double x, double y) => new(
        (x - PageBounds.Left) / (PageBounds.Right - PageBounds.Left) * RenderSize.Width,
        (y - PageBounds.Top) / (PageBounds.Bottom - PageBounds.Top) * RenderSize.Height);

    private bool ContainsLocal(Point point) => Link is { } link && RenderSize.Width > 0 && RenderSize.Height > 0 &&
        link.Regions.Any(region => region.Contains(
            PageBounds.Left + point.X / RenderSize.Width * (PageBounds.Right - PageBounds.Left),
            PageBounds.Top + point.Y / RenderSize.Height * (PageBounds.Bottom - PageBounds.Top)));

    protected override HitTestResult? HitTestCore(Point point)
    {
        var hit = base.HitTestCore(point);
        return hit is not null && ContainsLocal(new Point(point.X - VisualBounds.X, point.Y - VisualBounds.Y)) ? hit : null;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new LinkPeer(this);

    private sealed class LinkPeer(PdfPageLinkButton button) : ButtonAutomationPeer(button)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Hyperlink;
        protected override string GetClassNameCore() => nameof(PdfPageLinkButton);

        protected override Point GetClickablePointCore()
        {
            if (button.Link is { } link && !IsOffscreenCore())
                foreach (var region in link.Regions)
                {
                    Point local = button.ToLocal(region.Points.Average(vertex => vertex.X), region.Points.Average(vertex => vertex.Y));
                    if (VisibleRootPoint(local) is { } point) return point;
                }
            return new Point(double.NaN, double.NaN);
        }

        private Point? VisibleRootPoint(Point point)
        {
            UIElement root = button;
            for (var ancestor = VisualTreeHelper.GetParent(button); ancestor is UIElement element;
                 ancestor = VisualTreeHelper.GetParent(element))
            {
                root = element;
                if (element.ClipToBounds && !new Rect(element.RenderSize).Contains(button.TranslatePoint(point, element)))
                    return null;
            }
            var relative = button.TranslatePoint(point, root);
            return new Rect(root.RenderSize).Contains(relative) ? relative : null;
        }
    }
}
