using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.PowerPoint;

public enum SlideInspectionKind { OutsideSlide, FontSubstitution, LowImageResolution, UnusedImage, UnusedSourceMaster, ExternalAction }

public sealed record SlideImageResolution(double HorizontalDpi, double VerticalDpi);

public sealed record SlideInspectionFinding(SlideInspectionKind Kind, string Detail, Guid? SlideId = null, Guid? ObjectId = null)
{
    public Guid? AssetId { get; init; }
    public LogicalBounds? ProposedBounds { get; init; }
    public SlideImageResolution? Resolution { get; init; }
    public FixedPageFontUse? Font { get; init; }
    public SlideCleanupOperations AvailableFix { get; init; }
}

public sealed class SlideInspectionPreview
{
    internal SlideInspectionPreview(DocumentSession session, Guid documentId, long revision, ImmutableArray<SlideInspectionFinding> findings,
        bool diagnosticsComplete, SlideCleanupOperations incompleteFixes)
    {
        _session = new(session);
        DocumentId = documentId;
        Revision = revision;
        Findings = findings;
        DiagnosticsComplete = diagnosticsComplete;
        _incompleteFixes = incompleteFixes;
    }

    private readonly SlideCleanupOperations _incompleteFixes;
    private readonly WeakReference<DocumentSession> _session;
    public Guid DocumentId { get; }
    public long Revision { get; }
    public ImmutableArray<SlideInspectionFinding> Findings { get; }
    public bool DiagnosticsComplete { get; }

    public SlideCleanupPreview PreviewCleanup(SlideCleanupOperations operations)
    {
        SlideCleanup.Validate(operations);
        return new(_session, DocumentId, Revision, operations, Findings.Where(item => (item.AvailableFix & operations) != 0).ToImmutableArray(),
            (_incompleteFixes & operations) == 0);
    }
}

public sealed class SlideCleanupPreview
{
    private readonly WeakReference<DocumentSession> _session;

    internal SlideCleanupPreview(WeakReference<DocumentSession> session, Guid documentId, long revision, SlideCleanupOperations operations,
        ImmutableArray<SlideInspectionFinding> changes, bool complete)
    {
        _session = session;
        DocumentId = documentId;
        Revision = revision;
        Operations = operations;
        Changes = changes;
        IsComplete = complete;
    }

    public Guid DocumentId { get; }
    public long Revision { get; }
    public SlideCleanupOperations Operations { get; }
    public ImmutableArray<SlideInspectionFinding> Changes { get; }
    public bool IsComplete { get; }
    public bool CanApply => IsComplete && !Changes.IsEmpty;
    internal bool BelongsTo(DocumentSession session) => _session.TryGetTarget(out var owner) && ReferenceEquals(owner, session);
}

internal static class SlideInspection
{
    internal static async Task<SlideInspectionPreview> InspectAsync(DocumentSession session, DocumentSnapshot snapshot,
        ImmutableArray<CompatibilityNotice> compatibility, double minimumImageDpi, CancellationToken token)
    {
        const int maximumFindings = 4096;
        if (!double.IsFinite(minimumImageDpi) || minimumImageDpi is < 1 or > 2400)
            throw new ArgumentOutOfRangeException(nameof(minimumImageDpi));
        if (snapshot.Document is not PresentationDocument deck)
            throw new ArgumentException("当前文档不是演示文稿。", nameof(snapshot));

        var findings = ImmutableArray.CreateBuilder<SlideInspectionFinding>();
        bool complete = true;
        var incompleteFixes = SlideCleanupOperations.None;
        foreach (var slide in deck.Slides)
        {
            var roots = slide.Objects.Select(item => item.Id).ToHashSet();
            foreach (var item in SlideObjectTree.Project(slide.Objects, includeGroups: true))
            {
                token.ThrowIfCancellationRequested();
                if (roots.Contains(item.Id) && SlideCleanup.Outside(item, deck))
                {
                    var fit = SlideCleanup.Fit(item, deck);
                    Add(new(SlideInspectionKind.OutsideSlide, fit is null ? "对象超出页面，无法仅通过移动完整移入。"
                        : $"移动至 X {fit.X:0.##}，Y {fit.Y:0.##} 磅，保留尺寸和旋转。", slide.Id, item.Id)
                    {
                        ProposedBounds = fit, AvailableFix = fit is null ? SlideCleanupOperations.None : SlideCleanupOperations.FitObjects
                    });
                }
                if (item.AssetId is { } assetId && deck.Assets.TryGetValue(assetId, out var asset))
                {
                    double sourceWidth = asset.PixelWidth * (1 - (item.Crop?.Left ?? 0) - (item.Crop?.Right ?? 0));
                    double sourceHeight = asset.PixelHeight * (1 - (item.Crop?.Top ?? 0) - (item.Crop?.Bottom ?? 0));
                    var resolution = new SlideImageResolution(sourceWidth * 72 / item.Bounds.Width, sourceHeight * 72 / item.Bounds.Height);
                    if (Math.Min(resolution.HorizontalDpi, resolution.VerticalDpi) < minimumImageDpi)
                        Add(new(SlideInspectionKind.LowImageResolution,
                            $"有效分辨率 {resolution.HorizontalDpi:N0} × {resolution.VerticalDpi:N0} DPI，低于 {minimumImageDpi:N0} DPI。", slide.Id, item.Id)
                            { AssetId = assetId, Resolution = resolution });
                }
                if (item.ClickAction is { Kind: SlideActionKind.External } action)
                    Add(new(SlideInspectionKind.ExternalAction, action.Address ?? "", slide.Id, item.Id)
                        { AvailableFix = SlideCleanupOperations.RemoveExternalActions });
            }
        }
        foreach (Guid assetId in SlideCleanup.UnusedImages(deck))
        {
            var asset = deck.Assets[assetId];
            Add(new(SlideInspectionKind.UnusedImage, $"{asset.PixelWidth} × {asset.PixelHeight} 像素 · {asset.Bytes.Length:N0} 字节")
                { AssetId = assetId, AvailableFix = SlideCleanupOperations.RemoveUnusedImages });
        }
        foreach (var notice in compatibility)
            if (notice.Code == "PPT-UNUSED-MASTER")
                Add(new(SlideInspectionKind.UnusedSourceMaster, notice.Location));
        var fonts = await DocumentOutput.InspectPresentationFontsAsync(snapshot, token).ConfigureAwait(false);
        complete &= fonts.IsComplete;
        foreach (var diagnostic in fonts.Diagnostics)
        {
            var font = diagnostic.Font;
            string family = font.RequestedFamily ?? "默认字体";
            string resolved = string.IsNullOrWhiteSpace(font.ResolvedFamily) ? "平台默认字体" : font.ResolvedFamily;
            string detail = (font.Issues & FixedPageFontIssue.RequestedFamilyMissing) != 0
                ? $"缺少 {family}，渲染使用 {resolved}。"
                : $"{family} → {resolved}。";
            if ((font.Issues & FixedPageFontIssue.StyleSubstituted) != 0) detail += "字重或字形已替代。";
            if ((font.Issues & FixedPageFontIssue.GlyphFallback) != 0) detail += "部分字符使用回退字体。";
            if ((font.Issues & FixedPageFontIssue.MissingGlyph) != 0)
                detail += $"缺少字符 {string.Join("、", font.MissingCodePoints.Select(code => $"U+{code:X4}"))}。";
            Add(new(SlideInspectionKind.FontSubstitution, detail, diagnostic.SlideId) { Font = font });
        }
        return new(session, deck.Id, snapshot.Revision, findings.ToImmutable(), complete, incompleteFixes);

        void Add(SlideInspectionFinding item)
        {
            if (findings.Count < maximumFindings) findings.Add(item);
            else
            {
                complete = false;
                incompleteFixes |= item.AvailableFix;
            }
        }
    }
}
