namespace Jalium.Works.Engine;

public sealed partial class WorkbookCalculation
{
    private GoalSeekObservation? _goalSeekObservation;

    internal (FormulaValue Value, bool DependsOnInput, bool UsesClock) ObserveGoalSeek(WorkbookDocument scenario,
        WorksheetFormulaCell target, WorksheetFormulaCell input, CancellationToken token)
    {
        var observation = new GoalSeekObservation(input, token);
        var calculation = new WorkbookCalculation(scenario, _timeProvider, _evaluationTime)
        {
            _goalSeekObservation = observation,
            _scenarioSpillCandidates = Candidates(SourceWorkbook)
        };
        var value = calculation.Value(target.SheetId, target.Address);
        return (value, observation.ReadInput, observation.UsesClock);
    }

    private sealed class GoalSeekObservation(WorksheetFormulaCell input, CancellationToken token)
    {
        internal bool ReadInput { get; private set; }
        internal bool UsesClock { get; set; }
        internal HashSet<(Guid Sheet, CellAddress Address)> VisitedSpills { get; } = [];

        internal void CheckCancellation() => token.ThrowIfCancellationRequested();

        internal void Read(Guid sheet, CellAddress address)
        {
            if (sheet == input.SheetId && address == input.Address) ReadInput = true;
        }

        internal void Read(Guid sheet, CellRange range)
        {
            if (sheet == input.SheetId && range.Contains(input.Address)) ReadInput = true;
        }
    }
}
