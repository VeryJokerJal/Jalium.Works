using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Publisher;

public enum PublicationKind { Flyer, Booklet, BusinessCard, Label, Envelope, Custom }
public enum PublicationFrameKind { Text, Rectangle, Ellipse, Image }
public enum PublicationSeverity { Warning, Error }

/// <summary>Values are bound by header name. Samples are used only when explicitly requested.</summary>
public sealed record PublicationField(string Name, string Sample, bool Required = true);

/// <summary>Geometry uses millimetres relative to the upper left trim corner. Font sizes use points.</summary>
public sealed record PublicationFrame(string Id, PublicationFrameKind Kind, double X, double Y, double Width, double Height)
{
    public string Text { get; init; } = "";
    public string Ink { get; init; } = "#163C37";
    public double PointSize { get; init; } = 12;
    public string? Typeface { get; init; }
    public bool Bold { get; init; }
    public ParagraphAlignment Alignment { get; init; }
    public string? NextFrame { get; init; }
    public Guid? AssetId { get; init; }
    public string AlternateText { get; init; } = "";
}

public sealed record PublicationPage(string Name, ImmutableArray<PublicationFrame> Frames);

/// <summary>One image or solid band on two adjoining trim pages. LeftPage is one-based.</summary>
public sealed record PublicationSpread(int LeftPage, PublicationFrame Artwork);

public sealed record PublicationTemplate(string Name, PublicationKind Kind, double Width, double Height,
    ImmutableArray<PublicationField> Fields, ImmutableArray<PublicationPage> Pages)
{
    public string Paper { get; init; } = "#FFFFFF";
    public double Bleed { get; init; } = 3;
    public bool CropMarks { get; init; }
    public ImmutableArray<PublicationFrame> Master { get; init; } = [];
    public ImmutableArray<PublicationSpread> Spreads { get; init; } = [];
    public ImmutableDictionary<Guid, RasterAsset> Images { get; init; } = ImmutableDictionary<Guid, RasterAsset>.Empty;
}

/// <summary>The first data record is numbered one, independently of any CSV header.</summary>
public sealed record PublicationRecord(ImmutableDictionary<string, string> Values);
public sealed record PublicationPageMap(int PageNumber, int RecordNumber, int TemplatePage, string Name);
public sealed record PublicationIssue(string Code, PublicationSeverity Severity, string Message,
    int? RecordNumber = null, int? PageNumber = null, string? FrameId = null);
public sealed record PublicationTextRun(int RecordNumber, int PageNumber, string FrameId, Guid ObjectId,
    string StoryId, int Start, int Length, int Remaining);

/// <summary>A snapshot. Reports, editable copies and PDF export always refer to these same records.</summary>
public sealed class PublicationProof
{
    internal PublicationProof(PublicationTemplate template, PresentationDocument document,
        ImmutableArray<PublicationPageMap> pages, ImmutableArray<PublicationTextRun> runs, ImmutableArray<PublicationIssue> issues)
    {
        Template = template;
        Document = document;
        Pages = pages;
        TextRuns = runs;
        Issues = issues;
    }

    public PublicationTemplate Template { get; }
    public PresentationDocument Document { get; }
    public ImmutableArray<PublicationPageMap> Pages { get; }
    public ImmutableArray<PublicationTextRun> TextRuns { get; }
    public ImmutableArray<PublicationIssue> Issues { get; }
    public bool CanExport => Issues.All(issue => issue.Severity != PublicationSeverity.Error);

    /// <summary>Creates a new, independent editable document. Block unresolved or overflowing content.</summary>
    public WorksSession CreateEditableCopy() => WorksSdk.FromDocument(CreatePresentation());

    public PresentationDocument CreatePresentation()
    {
        EnsureReady();
        return Document with { Id = Guid.NewGuid() };
    }

    public Task<PdfPressResult> RenderPressPdfAsync(PdfPressOptions? options = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        EnsureReady();
        var bleed = PdfBleed.Millimeters(Template.Bleed);
        if (options is not null && options.Bleed != default && options.Bleed != bleed)
            throw new ArgumentException("出血尺寸与已检查的版面不同，请重新排版。", nameof(options));
        return DocumentOutput.RenderPressPdfAsync(new(0, Document), Template.Name,
            (options ?? new()) with { Bleed = bleed }, cancellationToken: token);
    }

    private void EnsureReady()
    {
        if (Issues.FirstOrDefault(issue => issue.Severity == PublicationSeverity.Error) is { } problem)
            throw new InvalidOperationException(problem.Message);
    }
}
