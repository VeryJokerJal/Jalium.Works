using System.Globalization;
using System.Numerics;
using Jalium.Works.Engine;

namespace Jalium.Works.Output;

public static partial class DocumentOutput
{
    internal static (PngPageReceipt Receipt, Action<FixedRasterSurface, Matrix3x2, CancellationToken> DrawTile)?
        PrepareManagedWorksheetPng(DocumentSnapshot snapshot, WorkbookDocument workbook, PngPageOptions options,
        CultureInfo? culture, CancellationToken token)
    {
        if (workbook.Sheets.IsDefaultOrEmpty) return null;
        using var renderer = new PageRenderer(snapshot, token, options.CalculationTime, culture: culture)
        {
            WorksheetSource = options.WorksheetSource
        };
        return renderer.PrepareManagedWorksheetPng(workbook, options);
    }

    private sealed partial class PageRenderer
    {
        internal (PngPageReceipt Receipt, Action<FixedRasterSurface, Matrix3x2, CancellationToken> DrawTile)?
            PrepareManagedWorksheetPng(WorkbookDocument workbook, PngPageOptions options)
        {
            if (!ManagedWordFonts.TryCreate(token, default, out _managedWordFonts, allowUnnamedLinuxFallback: true, culture: culture))
                return null;
            ManagedPageRaster? raster = null;
            var target = new WorksheetPageTarget((number, width, height) =>
            {
                if (number != options.PageNumber) return null;
                var receipt = PngPageWriter.Prepare(snapshot.Revision, options, width, height);
                raster = new(receipt, width, height, options.Background == PngBackground.Transparent ? 0 : 0xffffffff, token);
                return new ManagedWorksheetPageDrawing(this, token, raster: raster);
            }, static () => { }, options.PageNumber);
            try
            {
                RenderWorkbook(target, workbook);
                if (raster is null) throw new ArgumentOutOfRangeException(nameof(options), "指定的页面不存在。");
                raster.VerifyState();
                return (raster.Receipt, raster.DrawTile);
            }
            catch (ManagedWordFontUnavailableException) { return null; }
            finally { raster?.Dispose(); }
        }
    }
}
