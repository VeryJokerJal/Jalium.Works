using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Sdk.UI;

namespace Jalium.Works.Excel;

public partial class ExcelEditor
{
    private readonly LatestUiRequest _dimensionRequests = new();

    private void ChangeWorksheetDimension(GridDimensionChange change)
    {
        if (!CanEdit || !TryCommitPendingInput() || Session is not { } session ||
            session.Snapshot is not { Document: WorkbookDocument workbook } snapshot ||
            ActiveSheet is not { } active || _calculation is not { } calculation)
            return;

        if (change is { Axis: WorksheetAxis.Column, Pixels: null })
        {
            _ = FitWorksheetColumnsAsync(session, snapshot, workbook, active.Id, change.Selection);
            return;
        }

        _dimensionRequests.Cancel();
        if (HasSheetGroup) ApplyGroupEdits(sheet => [Prepare(sheet)]);
        else
        {
            try { Execute(Prepare(active)); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException)
            {
                Report?.Invoke(error.Message);
                SetStatus(error.Message);
            }
        }

        DocumentEdit Prepare(Worksheet sheet)
        {
            if (change.Pixels is not { } pixels) return ExcelSdk.PrepareAutoFit(sheet, calculation, change.Axis, change.Selection);
            double size = change.Axis == WorksheetAxis.Row ? Math.Clamp(pixels * WorksheetGridLayout.PointsPerPixel, 1, 409) :
                WorksheetGridLayout.WidthFromPixels(pixels, DocumentOutput.WorksheetDigitWidth(calculation));
            return ExcelSdk.PrepareAxisSizes(sheet, change.Axis, change.Selection, size);
        }
    }

    private async Task FitWorksheetColumnsAsync(DocumentSession session, DocumentSnapshot snapshot, WorkbookDocument workbook,
        Guid activeSheet, WorksheetSelection selection)
    {
        using var request = _dimensionRequests.Begin();
        if (request is null) return;
        var token = request.Token;
        var targets = GroupSheets(workbook);
        SetStatus("正在测量选中列…");
        try
        {
            var edit = await Task.Run(() =>
            {
                var calculation = new WorkbookCalculation(workbook);
                var changes = targets.Select(sheet => ExcelSdk.PrepareAutoFit(sheet, calculation, WorksheetAxis.Column, selection, token)).ToArray();
                return changes.Length == 1 ? changes[0] : new EditBatch([.. changes]);
            }, token).ConfigureAwait(false);
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                if (!ReferenceEquals(Session, session) || ActiveSheet?.Id != activeSheet) return;
                if (_cellDraft is not null)
                {
                    SetStatus("请完成单元格编辑后再适应列宽。");
                    return;
                }
                SetStatus("已完成列宽测量");
                SubmitValidatedInput(edit, source: snapshot, groupEdit: true);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            await UiState.PublishAsync(Dispatcher, request, () =>
            {
                Report?.Invoke(error.Message);
                SetStatus(error.Message);
            }).ConfigureAwait(false);
        }
    }
}
