using System.Globalization;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;

internal static class PdfFormExample
{
    internal static async Task VerifyAsync(string? blankPath, string? filledPath, CancellationToken token)
    {
        using var blank = CreateSyntheticForm();
        await using var session = await PdfSdk.OpenAsync(blank, new WorksOpenOptions("DeliveryForm.pdf"), token);
        var report = await PdfSdk.ReadFormAsync(session, cancellationToken: token);
        var customer = report.Fields.Single(field => field.Name == "Customer");
        if (!customer.CanFill || customer.Widgets.Single().PageNumber != 1 || report.HasXfa)
            throw new InvalidDataException("The blank AcroForm did not expose its editable customer widget.");
        var filled = await PdfSdk.FillFormAsync(session,
            [new("Customer", ["验收 Review"]), new("Quantity", ["5"]), new("Fee", ["2.75"])], cancellationToken: token);
        await using var working = PdfSdk.FromDocument(filled);
        using var output = new MemoryStream();
        await working.SaveCopyAsync(output, DocumentFormat.Pdf, cancellationToken: token);
        output.Position = 0;
        await using var reopened = await PdfSdk.OpenAsync(output, new WorksOpenOptions("FilledForm.pdf"), token);
        var fields = (await PdfSdk.ReadFormAsync(reopened, cancellationToken: token)).Fields;
        if (fields.Single(field => field.Name == "Customer").Values.Single() != "验收 Review" ||
            fields.Single(field => field.Name == "Total").Values.Single() != "7.75" ||
            !fields.Single(field => field.Name == customer.Name).Widgets.SequenceEqual(customer.Widgets))
            throw new InvalidDataException("The filled AcroForm did not preserve its field values, calculation or widget locations.");
        if (blankPath is not null) await WriteCopy(blank, blankPath, token);
        if (filledPath is not null) await WriteCopy(output, filledPath, token);
        Console.WriteLine("Reopened a filled AcroForm with native widget appearances and a calculated total.");
    }

    private static async Task WriteCopy(MemoryStream data, string path, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        data.Position = 0;
        await data.CopyToAsync(file, token);
    }

    private static MemoryStream CreateSyntheticForm()
    {
        const string labels = """
            BT /Helv 19 Tf 26 278 Td (Delivery review) Tj ET
            BT /Helv 10 Tf 26 241 Td (Customer) Tj ET
            BT /Helv 10 Tf 26 198 Td (Quantity) Tj ET
            BT /Helv 10 Tf 26 155 Td (Fee) Tj ET
            BT /Helv 10 Tf 26 112 Td (Total) Tj ET
            0.8 G 26 259 m 368 259 l S
            """;
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R >>",
            "<< /Type /Pages /Count 1 /Kids [3 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 305] /Resources << /Font << /Helv 10 0 R >> >> /Contents 4 0 R /Annots [6 0 R 7 0 R 8 0 R 9 0 R] >>",
            $"<< /Length {Encoding.ASCII.GetByteCount(labels)} >>\nstream\n{labels}\nendstream",
            "<< /Fields [6 0 R 7 0 R 8 0 R 9 0 R] /DA (/Helv 11 Tf 0 g) /DR << /Font << /Helv 10 0 R >> >> /CO [9 0 R] /NeedAppearances true >>",
            "<< /Type /Annot /Subtype /Widget /FT /Tx /F 4 /Ff 2 /T (Customer) /TU (Customer name) /MaxLen 32 /Rect [110 231 365 253] /P 3 0 R /MK << /BC [0.32 0.45 0.40] /BG [0.96 0.98 0.97] >> >>",
            """<< /Type /Annot /Subtype /Widget /FT /Tx /F 4 /T (Quantity) /Rect [110 187 220 210] /P 3 0 R /AA << /V << /S /JavaScript /JS (AFRange_Validate\(true, 0, true, 50\);) >> >> >>""",
            "<< /Type /Annot /Subtype /Widget /FT /Tx /F 4 /T (Fee) /Rect [110 143 220 167] /P 3 0 R >>",
            """<< /Type /Annot /Subtype /Widget /FT /Tx /F 4 /Ff 1 /T (Total) /Rect [110 100 220 124] /P 3 0 R /AA << /C << /S /JavaScript /JS (AFSimple_Calculate\("SUM", new Array\("Quantity", "Fee"\)\);) >> >> >>""",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>"
        ];
        var stream = new MemoryStream();
        void Write(string text) => stream.Write(Encoding.ASCII.GetBytes(text));
        Write("%PDF-1.7\n");
        var positions = new List<long>();
        for (int index = 0; index < objects.Length; index++)
        {
            positions.Add(stream.Position);
            Write(FormattableString.Invariant($"{index + 1} 0 obj\n{objects[index]}\nendobj\n"));
        }
        long xref = stream.Position;
        Write(FormattableString.Invariant($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n"));
        foreach (long position in positions)
            Write(position.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        Write(FormattableString.Invariant($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"));
        stream.Position = 0;
        return stream;
    }
}
