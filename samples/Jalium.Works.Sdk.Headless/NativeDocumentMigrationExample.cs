using System.Text;
using System.Text.Json.Nodes;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

internal static class NativeDocumentMigrationExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var workspace = Directory.CreateTempSubdirectory("works-jwork-schema-");
        try
        {
            string source = Path.Combine(workspace.FullName, "legacy.jwork");
            string result = Path.Combine(workspace.FullName, "upgraded.jwork");
            const string marker = "JALIUM-WORKS\n";
            const string fixture = marker + """
                {
                  "schemaVersion": 1,
                  "document": {
                    "$document": "text",
                    "id": "ab9cdfd4-88d0-4231-8114-737a38098fa8",
                    "paragraphs": [{
                      "id": "ba53ab5e-0d6d-468f-bdcb-c236d26d4c26",
                      "runs": [{"text": "Legacy text", "format": {}}]
                    }],
                    "page": {}
                  }
                }
                """;
            await File.WriteAllBytesAsync(source, Encoding.UTF8.GetBytes(fixture), token);
            var original = await File.ReadAllBytesAsync(source, token);
            var preview = await WorksSdk.PreviewNativeMigrationAsync(source, token);
            var receipt = await WorksSdk.UpgradeNativeAsync(preview, result, token);
            var current = await WorksSdk.PreviewNativeMigrationAsync(result, token);
            await using var upgraded = await WorksSdk.OpenAsync(result, token);
            if (!preview.RequiresUpgrade || preview.SourceSchemaVersion != 1 || current.RequiresUpgrade ||
                current.SourceSchemaVersion != 2 || current.ModelSchemaVersion != 1 ||
                receipt.TargetSha256 != current.SourceSha256 || upgraded.DocumentId != preview.DocumentId ||
                upgraded.GetSnapshot().Document is not TextDocument document ||
                document.Paragraphs.Single().Text != "Legacy text" || !document.FieldSpans.IsEmpty ||
                !document.Paragraphs.Single().PhoneticGuides.IsEmpty ||
                !(await File.ReadAllBytesAsync(source, token)).SequenceEqual(original))
                throw new InvalidDataException("JWORK migration did not preserve the original and its editable text.");

            string olderCurrent = Path.Combine(workspace.FullName, "older-current.jwork");
            string upgradedJson = await File.ReadAllTextAsync(result, token);
            var envelope = JsonNode.Parse(upgradedJson[marker.Length..])!.AsObject();
            if (!envelope["model"]!.AsObject().Remove("fieldSpans"))
                throw new InvalidDataException("The upgraded JWORK did not write the directory field collection.");
            if (!envelope["model"]!["paragraphs"]![0]!.AsObject().Remove("phoneticGuides"))
                throw new InvalidDataException("The upgraded JWORK did not write the phonetic guide collection.");
            await File.WriteAllTextAsync(olderCurrent, marker + envelope.ToJsonString(), token);
            await using var existing = await WorksSdk.OpenAsync(olderCurrent, token);
            if (existing.GetSnapshot().Document is not TextDocument compatible || !compatible.FieldSpans.IsEmpty ||
                compatible.Paragraphs.Single().Text != "Legacy text" || !compatible.Paragraphs.Single().PhoneticGuides.IsEmpty)
                throw new InvalidDataException("An older JWORK v2 document without directory fields or readings could not be reopened.");
        }
        finally { workspace.Delete(recursive: true); }
        Console.WriteLine("Upgraded a legacy JWORK copy and preserved its original bytes and document identity.");
    }
}
