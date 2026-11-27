using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Pdf;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using ModelPdf = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class PdfFormTests
{
    [Fact]
    public async Task WritesNativeFieldsAndNormalWidgetAppearancesAcrossPages()
    {
        var original = MakeForm();
        var before = await Read(original);
        Assert.False(before.HasXfa);
        Assert.False(before.HasSignatures);
        var customer = before.Fields.Single(field => field.Name == "Order.Customer");
        Assert.Equal(new[] { 1, 2 }, customer.Widgets.Select(widget => widget.PageNumber));
        Assert.True(customer.IsRequired);
        Assert.Equal(24, customer.MaxLength);
        Assert.True(customer.CanFill);
        Assert.False(before.Fields.Single(field => field.Name == "Signer").CanFill);

        var filled = await Fill(original, new("Order.Customer", ["李明"]), new("Delivered", ["Yes"]),
            new("Shipping", ["Priority"]), new("Regions", ["B", "C"]));
        Assert.Empty((await Read(original)).Fields.Single(field => field.Name == customer.Name).Values);
        var after = await Read(filled);
        Assert.Equal("李明", after.Fields.Single(field => field.Name == customer.Name).Values.Single());
        Assert.Equal("Yes", after.Fields.Single(field => field.Name == "Delivered").Values.Single());
        Assert.Equal("Priority", after.Fields.Single(field => field.Name == "Shipping").Values.Single());
        Assert.Equal(new[] { "B", "C" }, after.Fields.Single(field => field.Name == "Regions").Values);
        Assert.Equal<PdfFormWidget>(customer.Widgets, after.Fields.Single(field => field.Name == customer.Name).Widgets);

        using var stream = new MemoryStream(filled.Bytes.ToArray());
        using var file = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
        var form = file.Internals.Catalog.Elements.GetDictionary("/AcroForm")!;
        var roots = form.Elements.GetArray("/Fields")!.Elements;
        var text = roots.GetDictionary(0)!.Elements.GetArray("/Kids")!.Elements.GetDictionary(0)!;
        var boxes = text.Elements.GetArray("/Kids")!.Elements;
        Assert.Equal("李明", text.Elements.GetString("/V"));
        Assert.NotNull(Appearance(boxes.GetDictionary(0)!));
        Assert.NotNull(Appearance(boxes.GetDictionary(1)!));
        var check = roots.GetDictionary(1)!;
        Assert.Equal("/Yes", check.Elements.GetName("/AS"));
        var radios = roots.GetDictionary(2)!.Elements.GetArray("/Kids")!.Elements;
        Assert.Equal("/Off", radios.GetDictionary(0)!.Elements.GetName("/AS"));
        Assert.Equal("/Priority", radios.GetDictionary(1)!.Elements.GetName("/AS"));
        var choice = roots.GetDictionary(3)!;
        var indexes = choice.Elements.GetArray("/I")!.Elements;
        Assert.Equal(1, indexes.GetInteger(0));
        Assert.Equal(2, indexes.GetInteger(1));
        Assert.Equal(1, choice.Elements.GetInteger("/TI"));
        Assert.Contains("0.16 0.35 0.58 rg", Appearance(choice)!);
    }

    [Fact]
    public async Task ValidationAndTopologicalCalculationPersistWithoutEvaluatingDocumentScripts()
    {
        var source = MakeForm(calculations: true);
        var report = await Read(source);
        var quantity = report.Fields.Single(field => field.Name == "Qty");
        Assert.True(quantity.CanFill, quantity.Restriction);
        Assert.False(report.Fields.Single(field => field.Name == "QuantityPrice").CanFill);
        var rejected = await Assert.ThrowsAsync<ArgumentException>(() => Fill(source,
            new("Price", ["10.50"]), new("Qty", ["21"])));
        Assert.Contains("数值范围", rejected.Message);
        Assert.Empty((await Read(source)).Fields.Single(field => field.Name == "Price").Values);

        var result = await Fill(source, new("Price", ["10.50"]), new("Qty", ["3"]), new("Fee", ["4"]));
        var changed = (await Read(result)).Fields.ToDictionary(field => field.Name);
        Assert.Equal("31.5", changed["QuantityPrice"].Values.Single());
        Assert.Equal("35.5", changed["Total"].Values.Single());
        using var stream = new MemoryStream(result.Bytes.ToArray());
        using var file = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
        var fields = file.Internals.Catalog.Elements.GetDictionary("/AcroForm")!.Elements.GetArray("/Fields")!.Elements;
        var total = fields.GetDictionary(fields.Count - 1)!;
        Assert.Equal("35.5", total.Elements.GetString("/V"));
        Assert.Contains(" c\n", Appearance(total)!);
        Assert.Contains("AFSimple_Calculate", total.Elements.GetDictionary("/AA")!.Elements.GetDictionary("/C")!.Elements.GetString("/JS"));
    }

    [Fact]
    public async Task BlocksHybridAndUnrecognizedCalculationsAndRedactsSensitiveFieldValues()
    {
        var xfa = MakeForm(xfa: true);
        var hybrid = await Read(xfa);
        Assert.True(hybrid.HasXfa);
        Assert.Contains(hybrid.Notices, notice => notice.Contains("XFA", StringComparison.Ordinal));
        Assert.All(hybrid.Fields, field => Assert.False(field.CanFill));
        await Assert.ThrowsAsync<NotSupportedException>(() => Fill(xfa, new PdfFormEdit("Order.Customer", ["A"])));

        var unsupported = MakeForm(calculations: true, useUnsupportedAction: true);
        var assessed = await Read(unsupported);
        Assert.Contains(assessed.Notices, notice => notice.Contains("计算", StringComparison.Ordinal));
        await Assert.ThrowsAsync<NotSupportedException>(() => Fill(unsupported, new PdfFormEdit("Qty", ["2"])));

        var password = (await Read(MakeForm())).Fields.Single(field => field.Name == "Private");
        Assert.Empty(password.Values);
        Assert.False(password.CanFill);
        await Assert.ThrowsAsync<ArgumentException>(() => Fill(MakeForm(), new PdfFormEdit("Order.Customer", [])));
        await Assert.ThrowsAsync<ArgumentException>(() => Fill(MakeForm(), new PdfFormEdit("Shipping", ["Outside-list"])));
    }

    private static async Task<ModelPdf> Fill(ModelPdf source, params PdfFormEdit[] edits)
    {
        await using var session = PdfSdk.FromDocument(source);
        return await PdfSdk.FillFormAsync(session, [.. edits]);
    }

    private static async Task<PdfFormReport> Read(ModelPdf source)
    {
        await using var session = PdfSdk.FromDocument(source);
        return await PdfSdk.ReadFormAsync(session);
    }

    private static string? Appearance(PdfDictionary widget) =>
        widget.Elements.GetDictionary("/AP")?.Elements.GetDictionary("/N")?.Stream?.UnfilteredValue is { } bytes
            ? Encoding.ASCII.GetString(bytes) : null;

    private static ModelPdf MakeForm(bool xfa = false, bool calculations = false, bool useUnsupportedAction = false)
    {
        using var file = new PdfDocument { Version = 17 };
        var first = file.AddPage();
        var second = file.AddPage();
        second.Rotate = 90;
        second.CropBox = new PdfRectangle(new XPoint(11, 40), new XPoint(500, 760));
        var form = new PdfDictionary(file);
        var roots = new PdfArray(file);
        file.Internals.AddObject(form);
        file.Internals.Catalog.Elements.SetValue("/AcroForm", form.Reference!);
        form.Elements.SetValue("/Fields", roots);
        form.Elements.SetString("/DA", "/None 10 Tf 0 g");
        form.Elements.SetInteger("/SigFlags", 1);
        if (xfa) form.Elements.SetString("/XFA", "synthetic hybrid");

        var order = Field(roots, "Order", "/Tx");
        var children = AttachKids(order);
        var customer = Field(children, "Customer", null);
        customer.Elements.SetValue("/Parent", order.Reference!);
        customer.Elements.SetInteger("/Ff", 2);
        customer.Elements.SetInteger("/MaxLen", 24);
        var customerWidgets = AttachKids(customer);
        Widget(Field(customerWidgets, null, null), first, 700, 25, customer);
        Widget(Field(customerWidgets, null, null), second, 615, 25, customer);

        var check = Field(roots, "Delivered", "/Btn");
        Widget(check, first, 651, 22);
        Button(check, "Yes");
        var shipping = Field(roots, "Shipping", "/Btn");
        shipping.Elements.SetInteger("/Ff", 1 << 15);
        var choices = AttachKids(shipping);
        foreach (string value in new[] { "Economy", "Priority" })
        {
            var radio = Field(choices, null, null);
            Widget(radio, first, value == "Economy" ? 620 : 594, 18, shipping);
            Button(radio, value);
        }
        var regions = Field(roots, "Regions", "/Ch");
        regions.Elements.SetInteger("/Ff", 1 << 21);
        Widget(regions, first, 481, 77);
        var options = new PdfArray(file);
        foreach (var (value, label) in new[] { ("A", "North"), ("B", "Central"), ("C", "East") })
        {
            var option = new PdfArray(file);
            option.Elements.Add(new PdfString(value));
            option.Elements.Add(new PdfString(label));
            options.Elements.Add(option);
        }
        regions.Elements.SetValue("/Opt", options);
        Widget(Field(roots, "Signer", "/Sig"), first, 420, 20);
        var password = Field(roots, "Private", "/Tx");
        password.Elements.SetInteger("/Ff", 1 << 13);
        password.Elements.SetString("/V", "synthetic sensitive field");
        Widget(password, first, 391, 20);

        if (calculations)
        {
            var qty = Field(roots, "Qty", "/Tx");
            Widget(qty, first, 360, 20);
            Action(qty, "/V", "AFRange_Validate(true, 0, true, 20);");
            Widget(Field(roots, "Price", "/Tx"), first, 330, 20);
            Widget(Field(roots, "Fee", "/Tx"), first, 300, 20);
            var totalBeforeFee = Field(roots, "QuantityPrice", "/Tx");
            totalBeforeFee.Elements.SetInteger("/Ff", 1);
            Widget(totalBeforeFee, first, 270, 20);
            Action(totalBeforeFee, "/C", """AFSimple_Calculate("PRD", new Array("Qty", "Price"));""");
            var total = Field(roots, "Total", "/Tx");
            Widget(total, first, 239, 20);
            Action(total, "/C", useUnsupportedAction
                ? """AFSimple_Calculate("SUM", new Array("QuantityPrice", "Fee")); app.alert("unexpected");"""
                : """AFSimple_Calculate("SUM", new Array("QuantityPrice", "Fee"));""");
            var orderOfCalculation = new PdfArray(file);
            orderOfCalculation.Elements.Add(totalBeforeFee.Reference!);
            orderOfCalculation.Elements.Add(total.Reference!);
            form.Elements.SetValue("/CO", orderOfCalculation);
        }

        using var stream = new MemoryStream();
        file.Save(stream, false);
        return new ModelPdf(Guid.NewGuid(), ImmutableArray.Create(stream.ToArray()));

        PdfDictionary Field(PdfArray target, string? name, string? kind)
        {
            var field = new PdfDictionary(file);
            if (name is not null) field.Elements.SetString("/T", name);
            if (kind is not null) field.Elements.SetName("/FT", kind);
            file.Internals.AddObject(field);
            target.Elements.Add(field.Reference!);
            return field;
        }

        PdfArray AttachKids(PdfDictionary parent)
        {
            var kids = new PdfArray(file);
            parent.Elements.SetValue("/Kids", kids);
            return kids;
        }

        void Widget(PdfDictionary field, PdfPage page, double y, double height, PdfDictionary? parent = null)
        {
            field.Elements.SetName("/Type", "/Annot");
            field.Elements.SetName("/Subtype", "/Widget");
            field.Elements.SetRectangle("/Rect", new PdfRectangle(new XPoint(75, y), new XPoint(280, y + height)));
            field.Elements.SetInteger("/F", 4);
            field.Elements.SetValue("/P", page.Reference!);
            if (parent is not null) field.Elements.SetValue("/Parent", parent.Reference!);
            if (page.Elements.GetArray("/Annots") is not { } annotations)
            {
                annotations = new PdfArray(file);
                page.Elements.SetValue("/Annots", annotations);
            }
            annotations.Elements.Add(field.Reference!);
        }

        void Button(PdfDictionary field, string state)
        {
            var options = new PdfDictionary(file);
            foreach (string name in new[] { "Off", state })
            {
                var graphic = new PdfDictionary(file);
                graphic.Elements.SetName("/Type", "/XObject");
                graphic.Elements.SetName("/Subtype", "/Form");
                graphic.Elements.SetRectangle("/BBox", new PdfRectangle(new XPoint(0, 0), new XPoint(205, 22)));
                graphic.CreateStream(Encoding.ASCII.GetBytes(name == "Off" ? "" : "0 g 3 3 10 10 re f\n"));
                file.Internals.AddObject(graphic);
                options.Elements.SetValue("/" + name, graphic.Reference!);
            }
            var appearances = new PdfDictionary(file);
            appearances.Elements.SetValue("/N", options);
            field.Elements.SetValue("/AP", appearances);
            field.Elements.SetName("/AS", "/Off");
        }

        void Action(PdfDictionary field, string key, string script)
        {
            var action = new PdfDictionary(file);
            action.Elements.SetName("/S", "/JavaScript");
            action.Elements.SetString("/JS", script);
            var actions = new PdfDictionary(file);
            actions.Elements.SetValue(key, action);
            field.Elements.SetValue("/AA", actions);
        }
    }
}
