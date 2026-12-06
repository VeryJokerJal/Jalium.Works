using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Pdf;
using Jalium.Works.PowerPoint;
using Jalium.Works.Word;

namespace Jalium.Works.Desktop;

internal sealed record WorkspaceDocumentKey(string? Path = null, Guid? RecoveryId = null)
{
    internal static Guid? ReadRecoveryId(DocumentTab tab) =>
        Guid.TryParseExact(System.IO.Path.GetFileNameWithoutExtension(tab.Document.RecoveryPath), "N", out var id) ? id : null;
}

internal sealed record StoredEditorView(WorkspaceDocumentKey Key, WorkspaceEditorView View);

internal sealed record WorkspaceEditorView(WordViewState? Word = null, ExcelViewState? Excel = null,
    PowerPointViewState? PowerPoint = null, PdfViewState? Pdf = null)
{
    internal static WorkspaceEditorView? Capture(DocumentTab tab) => tab.Editor switch
    {
        WordEditor word when word.CaptureViewState() is { } view => new(Word: view),
        ExcelEditor excel when excel.CaptureViewState() is { } view => new(Excel: view),
        PowerPointEditor powerPoint when powerPoint.CaptureViewState() is { } view => new(PowerPoint: view),
        PdfReader pdf when pdf.CaptureViewState() is { } view => new(Pdf: view),
        _ => null
    };

    internal void Restore(DocumentTab tab)
    {
        switch (tab.Editor)
        {
            case WordEditor word when Word is not null: word.RestoreViewState(Word); break;
            case ExcelEditor excel when Excel is not null: excel.RestoreViewState(Excel); break;
            case PowerPointEditor powerPoint when PowerPoint is not null: powerPoint.RestoreViewState(PowerPoint); break;
            case PdfReader pdf when Pdf is not null: pdf.RestoreViewState(Pdf); break;
        }
    }

    internal bool SameAs(WorkspaceEditorView? prior) => prior is not null && Word == prior.Word &&
        PowerPoint == prior.PowerPoint && Pdf == prior.Pdf &&
        SameExcelView(Excel, prior.Excel);

    private static bool SameExcelView(ExcelViewState? left, ExcelViewState? right) =>
        ReferenceEquals(left, right) || left is not null && right is not null &&
        left.WorksheetId == right.WorksheetId && left.WorksheetName == right.WorksheetName &&
        left.ReadingTheme == right.ReadingTheme &&
        WorksheetViewportState.Equal(left.Viewport, right.Viewport) && WorksheetSplitView.Equal(left.SplitView, right.SplitView) &&
        left.SelectedWorksheets.AsSpan().SequenceEqual(right.SelectedWorksheets.AsSpan());
}
