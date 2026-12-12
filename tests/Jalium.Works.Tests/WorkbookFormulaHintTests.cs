using Jalium.Works.Engine;
using Jalium.Works.Excel;

namespace Jalium.Works.Tests;

public sealed class WorkbookFormulaHintTests
{
    [Theory]
    [InlineData("=MID(A1,", "MID", 1, "start_num")]
    [InlineData("=IF(1,MID(A1,3,2),", "IF", 2, "value_if_false")]
    [InlineData("=IF(1,MID(A1,3,", "MID", 2, "num_chars")]
    [InlineData("=MID(LEFT(A1,3),(", "MID", 1, "start_num")]
    [InlineData("=MID(\"A,B,)(", "MID", 0, "text")]
    [InlineData("=MID(\"A,\"\"B,)\"\"\",2,", "MID", 2, "num_chars")]
    [InlineData("=SUM('Q1,(sales)'!A1,", "SUM", 1, "number2")]
    [InlineData("=MID({\"A,B\",\"C\";\"D\",\"E\"},", "MID", 1, "start_num")]
    [InlineData("=LEFT(Data[[#Data],[标题,一]],", "LEFT", 1, "num_chars")]
    [InlineData("=LEFT(Data[标题,一", "LEFT", 0, "text")]
    [InlineData("=MID(R[-1]C[2],2,", "MID", 2, "num_chars")]
    [InlineData("=_xlfn._xlws.FILTER(A1:A2,", "FILTER", 1, "include")]
    [InlineData("=SUBSTITUTE(A1,\"old\",\"new\",", "SUBSTITUTE", 3, "instance_num")]
    [InlineData("=SUM(A1,B1,C1,D1,", "SUM", 4, null)]
    public void ToleratesIncompleteNestedLocalizedAndStructuredDrafts(string draft, string name, int index, string? parameter)
    {
        var hint = Assert.IsType<WorksheetFormulaHint>(WorkbookCalculation.GetFormulaHint(draft, draft.Length));
        Assert.Equal(name, hint.Function.Name);
        Assert.Equal(index, hint.ArgumentIndex);
        Assert.Equal(parameter, hint.Parameter);
        Assert.False(hint.IsExtraArgument);
        Assert.Same(hint.Function, WorkbookFunctionCatalog.Find(draft.Substring(hint.NameStart, hint.NameLength)));
    }

    [Theory]
    [InlineData("ordinary text =LEFT(")]
    [InlineData("=UNKNOWN(A1,")]
    [InlineData("=MID(A1,2,1)")]
    [InlineData("=LET(MID,LAMBDA(x,x),MID(")]
    [InlineData("=LAMBDA(MID,MID(")]
    [InlineData("='other sheet'!LEFT(")]
    [InlineData("=\"LEFT(A1,")]
    [InlineData("=)MID(")]
    public void DoesNotInventBuiltinHelpForTextNamesOrClosedCalls(string draft) =>
        Assert.Null(WorkbookCalculation.GetFormulaHint(draft, draft.Length));

    [Fact]
    public void CaretUsesUtf16CoordinatesAndHandlesOptionalAndSurplusParameters()
    {
        const string draft = """=IF(TRUE,LEFT("🧭",2),0)""";
        int index = draft.IndexOf(",2", StringComparison.Ordinal);
        var first = WorkbookCalculation.GetFormulaHint(draft, index)!;
        Assert.Equal("LEFT", first.DisplayName);
        Assert.Equal(draft.IndexOf("LEFT", StringComparison.Ordinal), first.NameStart);
        Assert.False(first.IsOptional);
        Assert.True(WorkbookCalculation.GetFormulaHint(draft, index + 1)!.IsOptional);
        Assert.Equal("IF", WorkbookCalculation.GetFormulaHint(draft, index + 3)!.DisplayName);
        Assert.True(WorkbookCalculation.GetFormulaHint("=LEN(A1,", 8)!.IsExtraArgument);
        Assert.False(WorkbookCalculation.GetFormulaHint("=NOW(", 5)!.IsExtraArgument);
        Assert.True(WorkbookCalculation.GetFormulaHint("=NOW(0", 6)!.IsExtraArgument);
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkbookCalculation.GetFormulaHint(draft, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkbookCalculation.GetFormulaHint(draft, draft.Length + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => WorkbookCalculation.GetFormulaHint(draft, 3, (WorksheetFormulaLocale)90));
    }

    [Fact]
    public void GermanDecimalCommaDoesNotAdvanceTheParameter()
    {
        const string draft = "=TEIL(A1;1,5;";
        var hint = WorkbookCalculation.GetFormulaHint(draft, draft.Length, WorksheetFormulaLocale.DeDe)!;
        Assert.Equal(2, hint.ArgumentIndex);
        Assert.Equal("MID", hint.Function.Name);
        Assert.Equal("TEIL(text; start_num; num_chars)", hint.Signature);
        const string hidden = "=LET(TEIL;LAMBDA(x;x);TEIL(";
        Assert.Null(WorkbookCalculation.GetFormulaHint(hidden, hidden.Length, WorksheetFormulaLocale.DeDe));
    }

    [Fact]
    public async Task SdkReadsOnlyTheSelectedRevisionAndRespectsSheetLocalFunctions()
    {
        var one = Worksheet.Create("一");
        var two = Worksheet.Create("二");
        var book = new WorkbookDocument(Guid.NewGuid(), [one, two])
        {
            DefinedNames = [new(Guid.NewGuid(), "IMAGE", one.Id, "=LAMBDA(x,x)")]
        };
        await using var session = ExcelSdk.FromDocument(book);
        long revision = session.GetSnapshot().Revision;
        const string draft = "=IMAGE(";
        Assert.Null(ExcelSdk.GetFormulaHint(session, one.Id, draft, draft.Length, revision: revision));
        var other = ExcelSdk.GetFormulaHint(session, two.Id, draft, draft.Length, revision: revision);
        Assert.Equal(WorkbookFunctionService.RemoteImage, other!.Function.Service);
        Assert.Equal(revision, session.GetSnapshot().Revision);
        Assert.Throws<ArgumentException>(() => ExcelSdk.GetFormulaHint(session, Guid.NewGuid(), draft, draft.Length));
    }
}
