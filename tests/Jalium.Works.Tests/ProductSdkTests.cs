using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Pdf;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class ProductSdkTests
{
    [Fact]
    public async Task ProductSdkRejectsAnotherDocumentKindAndLeavesTheInputOpen()
    {
        await using var source = ExcelSdk.Create();
        using var input = new MemoryStream();
        await source.SaveCopyAsync(input, WorksFormat.Xlsx);
        input.Position = 0;

        var error = await Assert.ThrowsAsync<WorksSdkException>(() => WordSdk.OpenAsync(input, new WorksOpenOptions("Budget.xlsx")));
        Assert.Equal("DOCUMENT_KIND_MISMATCH", error.Diagnostic.Code);
        Assert.True(input.CanRead);

        input.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(input, new WorksOpenOptions("Budget.xlsx"));
        Assert.Single(ExcelSdk.GetDocument(reopened).Sheets);
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.GetDocument(reopened));
    }

    [Fact]
    public void HeadlessProductAssembliesReferenceNeitherJaliumUiNorAnotherProduct()
    {
        var products = new[] { typeof(WordSdk), typeof(ExcelSdk), typeof(PowerPointSdk), typeof(PdfSdk) };
        var productNames = products.Select(product => product.Assembly.GetName().Name!).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(4, productNames.Count);
        foreach (var type in products.Append(typeof(WorksSdk)))
        {
            var references = type.Assembly.GetReferencedAssemblies();
            Assert.DoesNotContain(references, assembly => assembly.Name!.StartsWith("Jalium.UI", StringComparison.Ordinal));
            Assert.DoesNotContain(references, assembly => productNames.Contains(assembly.Name!));
        }
    }
}
