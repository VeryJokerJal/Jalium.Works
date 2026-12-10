using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class ExcelXlsbExample
{
    internal static async Task<int> VerifyAsync(CancellationToken token)
    {
        using var source = new MemoryStream(CreateWorkbook());
        await using var session = await ExcelSdk.OpenAsync(source, new("data.xlsb"), token);
        if (session.SourceFormat != DocumentFormat.Xlsb) throw new InvalidDataException("XLSB package was not recognized.");
        var before = ExcelSdk.GetDocument(session);
        var sheet = before.Sheets.Single();
        var amount = new CellAddress(0, 0);
        var formula = new CellAddress(0, 1);
        if (new WorkbookCalculation(before).Inspect(sheet.Id, formula).Value.Number != 10)
            throw new InvalidDataException("Binary formula was not imported.");
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "xlsb.example",
            [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(amount, new("7.25", CellValueKind.Number)))]));
        using var edited = new MemoryStream();
        await session.SaveCopyAsync(edited, DocumentFormat.Xlsb, cancellationToken: token);
        edited.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(edited, new("edited.xlsb"), token);
        var after = ExcelSdk.GetDocument(reopened);
        if (after.Sheets.Single().Cells[amount].Input != "7.25" ||
            new WorkbookCalculation(after).Inspect(after.Sheets[0].Id, formula).Value.Number != 14.5)
            throw new InvalidDataException("XLSB value or formula did not survive the package save.");
        Console.WriteLine("EXCEL_XLSB_ROUNDTRIP_OK");
        return 0;
    }

    private static byte[] CreateWorkbook()
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            const string opc = "http://schemas.openxmlformats.org/package/2006";
            const string office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            AddText("[Content_Types].xml", $"""
                <Types xmlns="{opc}/content-types"><Default Extension="rels" ContentType="{opc}/relationships+xml"/>
                  <Default Extension="bin" ContentType="application/vnd.ms-excel.sheet.binary.macroEnabled.main"/>
                  <Override PartName="/xl/worksheets/sheet1.bin" ContentType="application/vnd.ms-excel.worksheet"/></Types>
                """);
            AddText("_rels/.rels", $"""
                <Relationships xmlns="{opc}/relationships"><Relationship Id="rId1" Type="{office}/officeDocument" Target="xl/workbook.bin"/></Relationships>
                """);
            AddText("xl/_rels/workbook.bin.rels", $"""
                <Relationships xmlns="{opc}/relationships"><Relationship Id="rId1" Type="{office}/worksheet" Target="worksheets/sheet1.bin"/></Relationships>
                """);

            var calculation = new byte[26];
            WriteUInt32LittleEndian(calculation.AsSpan(4), 1);
            WriteUInt16LittleEndian(calculation.AsSpan(24), 10);
            AddRecords("xl/workbook.bin", (131, []), (143, []),
                (156, [0, 0, 0, 0, 1, 0, 0, 0, .. Wide("rId1"), .. Wide("Data")]), (144, []), (157, calculation), (132, []));

            var row = new byte[25];
            WriteUInt32LittleEndian(row.AsSpan(13), 1);
            WriteUInt32LittleEndian(row.AsSpan(21), 1);
            var scalar = new byte[16];
            WriteDoubleLittleEndian(scalar.AsSpan(8), 5);
            // An A1 reference, integer 2 and multiply, encoded in the worksheet formula token stream.
            byte[] tokens = [0x44, 0, 0, 0, 0, 0, 0xc0, 0x1e, 2, 0, 5];
            var result = new byte[26 + tokens.Length];
            result[0] = 1;
            WriteDoubleLittleEndian(result.AsSpan(8), 10);
            WriteUInt32LittleEndian(result.AsSpan(18), (uint)tokens.Length);
            tokens.CopyTo(result.AsSpan(22));
            AddRecords("xl/worksheets/sheet1.bin", (129, []), (145, []), (0, row), (5, scalar), (9, result), (146, []), (130, []));

            void AddText(string name, string xml)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(Encoding.UTF8.GetBytes(xml));
            }

            void AddRecords(string name, params (int Type, byte[] Payload)[] records)
            {
                using var entry = zip.CreateEntry(name).Open();
                foreach (var (type, payload) in records)
                {
                    WriteVariable(entry, type);
                    WriteVariable(entry, payload.Length);
                    entry.Write(payload);
                }
            }
        }
        return output.ToArray();
    }

    private static byte[] Wide(string text)
    {
        var result = new byte[4 + text.Length * 2];
        WriteUInt32LittleEndian(result, (uint)text.Length);
        Encoding.Unicode.GetBytes(text, result.AsSpan(4));
        return result;
    }

    private static void WriteVariable(Stream output, int value)
    {
        while (value >= 128)
        {
            output.WriteByte((byte)((value & 127) | 128));
            value >>= 7;
        }
        output.WriteByte((byte)value);
    }
}
