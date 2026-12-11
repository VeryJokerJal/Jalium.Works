using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class NativeDocumentMigrationTests : IDisposable
{
    private const string Marker = "JALIUM-WORKS\n";
    private const string WorkbookId = "8f16fada-acb5-46a6-9de3-acd4290c156b";
    private const string SheetId = "741554f7-f466-4840-80cf-0d8092a2213d";
    private const string Model = """
        {
          "$document": "workbook",
          "id": "8f16fada-acb5-46a6-9de3-acd4290c156b",
          "sheets": [{
            "id": "741554f7-f466-4840-80cf-0d8092a2213d",
            "name": "Budget",
            "cells": { "A1": {"input": "2"}, "A2": {"input": "=A1*3"} }
          }]
        }
        """;
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("works-native-upgrade-");

    [Fact]
    public async Task LegacyRoundTripCopiesExactBytesAndExplicitMigrationPreservesSemanticIdentity()
    {
        var path = P("legacy.jwork");
        var original = await Write(path, Legacy());
        await using var legacy = await WorksSdk.OpenAsync(path);
        Assert.Equal(Guid.Parse(WorkbookId), legacy.DocumentId);
        Assert.Contains(legacy.Compatibility, item => item.Code == "JWORK_LEGACY_SCHEMA" && item.Impact == CompatibilityImpact.Information);
        Assert.Equal(6d, Value(legacy));
        Assert.False(legacy.PreviewSave(path).RequiresNewDestination);
        var originalPlan = legacy.PreflightSave(path);
        Assert.Equal(SavePreflightState.PreservesSource, originalPlan.State);
        Assert.True(originalPlan.IsOriginal);
        Assert.True(originalPlan.IsExactCopy);
        using var copy = new MemoryStream();
        await legacy.SaveCopyWithPreflightAsync(copy, legacy.PreflightSave(Format.Works));
        Assert.Equal(original, copy.ToArray());
        await legacy.SaveAsync(path, new() { Preflight = originalPlan });
        Assert.Equal(original, await File.ReadAllBytesAsync(path));

        var preview = await WorksSdk.PreviewNativeMigrationAsync(path);
        Assert.True(preview.RequiresUpgrade);
        Assert.Equal((1, 2, 1), (preview.SourceSchemaVersion, preview.TargetSchemaVersion, preview.ModelSchemaVersion));
        Assert.Equal(Guid.Parse(WorkbookId), preview.DocumentId);
        Assert.Equal(DocumentKind.Workbook, preview.Kind);
        Assert.Equal(original.LongLength, preview.SourceByteLength);
        var target = P("upgraded.jwork");
        var receipt = await WorksSdk.UpgradeNativeAsync(preview, target);
        Assert.Equal(preview, receipt.Source);
        Assert.Equal(target, receipt.TargetPath);
        Assert.NotEqual(preview.SourceSha256, receipt.TargetSha256);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        var targetBytes = await File.ReadAllBytesAsync(target);
        Assert.Equal(receipt.TargetByteLength, targetBytes.LongLength);
        using var upgraded = ParsePackage(targetBytes);
        Assert.Equal(2, upgraded.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(1, upgraded.RootElement.GetProperty("modelSchemaVersion").GetInt32());
        Assert.False(upgraded.RootElement.TryGetProperty("document", out _));
        Assert.Equal(WorkbookId, upgraded.RootElement.GetProperty("model").GetProperty("id").GetString());
        await using var reopened = await WorksSdk.OpenAsync(target);
        Assert.Equal(legacy.DocumentId, reopened.DocumentId);
        Assert.Equal(6d, Value(reopened));
        var current = await WorksSdk.PreviewNativeMigrationAsync(target);
        Assert.False(current.RequiresUpgrade);
        var notRequired = await Assert.ThrowsAsync<WorksSdkException>(() => WorksSdk.UpgradeNativeAsync(current, P("irrelevant.jwork")));
        Assert.Equal("JWORK_MIGRATION_NOT_REQUIRED", notRequired.Diagnostic.Code);
    }

    [Fact]
    public async Task CurrentTextPackagesWrittenBeforeMultilineFieldsHaveAnEmptyFieldCollection()
    {
        var path = P("older-text.jwork");
        await using (var session = WorksSdk.Create(DocumentKind.Text))
            await session.SaveAsync(path);
        var bytes = await File.ReadAllBytesAsync(path);
        var package = JsonNode.Parse(bytes.AsSpan(Marker.Length))!.AsObject();
        Assert.True(package["model"]!.AsObject().Remove("fieldSpans"));
        await Write(path, Marker + package.ToJsonString());

        await using var reopened = await WorksSdk.OpenAsync(path);
        var text = Assert.IsType<TextDocument>(reopened.GetSnapshot().Document);
        Assert.False(text.FieldSpans.IsDefault);
        Assert.Empty(text.FieldSpans);
        Assert.False((await WorksSdk.PreviewNativeMigrationAsync(path)).RequiresUpgrade);
    }

    [Fact]
    public async Task EditedLegacyRequiresANewPathAndTheNewCurrentFileCanBeUpdatedNormally()
    {
        var path = P("legacy.jwork");
        var original = await Write(path, Legacy());
        await using var legacy = await WorksSdk.OpenAsync(path);
        Set(legacy, "4");
        var preview = legacy.PreviewSave(path);
        Assert.True(preview.RequiresNewDestination);
        Assert.Contains(preview.Notices, item => item.Code == "JWORK_UPGRADE_COPY_REQUIRED");
        var preflight = legacy.PreflightSave(path);
        Assert.Equal(SavePreflightState.RequiresNewDestination, preflight.State);
        Assert.True(preflight.IsOriginal);
        Assert.False(preflight.IsExactCopy);
        Assert.Contains(preflight.Notices, item => item.Code == "JWORK_UPGRADE_COPY_REQUIRED");
        var blocked = await Assert.ThrowsAsync<WorksSdkException>(() => legacy.SaveAsync(path,
            new(AllowLoss: true, Overwrite: true) { Preflight = preflight }));
        Assert.Equal("JWORK_LEGACY_ORIGINAL_PROTECTED", blocked.Diagnostic.Code);
        await using var other = WorksSdk.Create(DocumentKind.Workbook);
        var unrelated = await Assert.ThrowsAsync<WorksSdkException>(() => other.SaveAsync(path, new(Overwrite: true)));
        Assert.Equal("JWORK_LEGACY_ORIGINAL_PROTECTED", unrelated.Diagnostic.Code);
        var target = P("new.jwork");
        Assert.False(legacy.PreviewSave(target).RequiresNewDestination);
        await legacy.SaveAsync(target);
        Assert.False(legacy.IsDirty);
        Assert.Equal(12d, Value(legacy));
        Set(legacy, "7");
        Assert.False(legacy.PreviewSave(target).RequiresNewDestination);
        await legacy.SaveAsync(target);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        await using var updated = await WorksSdk.OpenAsync(target);
        Assert.Equal(21d, Value(updated));
    }

    [Theory]
    [InlineData("envelope", "JWORK_SCHEMA_UNSUPPORTED")]
    [InlineData("model-version", "JWORK_MODEL_SCHEMA_UNSUPPORTED")]
    [InlineData("nested-member", "JWORK_PAYLOAD_UNRECOGNIZED")]
    [InlineData("legacy-member", "JWORK_PAYLOAD_UNRECOGNIZED")]
    [InlineData("duplicate-key", "JWORK_PAYLOAD_UNRECOGNIZED")]
    [InlineData("missing-model-version", "JWORK_PAYLOAD_UNRECOGNIZED")]
    public async Task FutureOrUnrecognizedPackagesCannotBeOpenedOrWrittenOver(string variant, string code)
    {
        var fixture = variant switch
        {
            "envelope" => Current(envelope: 99),
            "model-version" => Current(modelVersion: 99),
            "nested-member" => Current(model: Model.Replace("\"input\": \"2\"", "\"input\": \"2\", \"futureFormatting\": [1,2]", StringComparison.Ordinal)),
            "legacy-member" => Legacy().Replace("\"input\": \"2\"", "\"input\": \"2\", \"futureFormatting\": [1,2]", StringComparison.Ordinal),
            "duplicate-key" => Current(model: Model.Replace("\"input\": \"2\"", "\"input\": \"2\", \"input\": \"9\"", StringComparison.Ordinal)),
            _ => Current().Replace("\"modelSchemaVersion\":1,", "", StringComparison.Ordinal)
        };
        var path = P("protected.jwork");
        var original = await Write(path, fixture);
        var opened = await Assert.ThrowsAsync<WorksSdkException>(() => WorksSdk.OpenAsync(path));
        Assert.Equal(code, opened.Diagnostic.Code);
        using var input = new MemoryStream(original);
        var stream = await Assert.ThrowsAsync<WorksSdkException>(() => WorksSdk.OpenAsync(input, new("protected.jwork")));
        Assert.Equal(code, stream.Diagnostic.Code);
        var preview = await Assert.ThrowsAsync<WorksSdkException>(() => WorksSdk.PreviewNativeMigrationAsync(path));
        Assert.Equal(code, preview.Diagnostic.Code);
        await using var fresh = WorksSdk.Create(DocumentKind.Workbook);
        var overwrite = await Assert.ThrowsAsync<WorksSdkException>(() => fresh.SaveAsync(path, new(AllowLoss: true, Overwrite: true)));
        Assert.Equal(code, overwrite.Diagnostic.Code);
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Empty(_folder.EnumerateFiles(".jalium-*.tmp"));
    }

    [Fact]
    public async Task FailedAndConcurrentUpgradesPreserveExistingPathsAndLeaveNoTemporaryFile()
    {
        var path = P("legacy.jwork");
        await Write(path, Legacy());
        var preview = await WorksSdk.PreviewNativeMigrationAsync(path);
        var inPlace = await Assert.ThrowsAsync<WorksSdkException>(() => WorksSdk.UpgradeNativeAsync(preview, path));
        Assert.Equal("JWORK_LEGACY_ORIGINAL_PROTECTED", inPlace.Diagnostic.Code);
        var occupied = P("occupied.jwork");
        var occupant = await Write(occupied, "existing bytes");
        var exists = await Assert.ThrowsAsync<WorksSdkException>(() => WorksSdk.UpgradeNativeAsync(preview, occupied));
        Assert.Equal("JWORK_MIGRATION_TARGET_EXISTS", exists.Diagnostic.Code);
        Assert.Equal(occupant, await File.ReadAllBytesAsync(occupied));

        var changed = await Write(path, Legacy() + "\n");
        var unavailable = P("unpublished.jwork");
        var stale = await Assert.ThrowsAsync<WorksSdkException>(() => WorksSdk.UpgradeNativeAsync(preview, unavailable));
        Assert.Equal("JWORK_MIGRATION_SOURCE_CHANGED", stale.Diagnostic.Code);
        Assert.False(File.Exists(unavailable));
        var latest = await WorksSdk.PreviewNativeMigrationAsync(path);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorksSdk.UpgradeNativeAsync(latest, unavailable, cancelled.Token));
        Assert.False(File.Exists(unavailable));

        var both = await Task.WhenAll(Attempt(), Attempt());
        Assert.Single(both, code => code == "success");
        Assert.Single(both, code => code == "JWORK_MIGRATION_TARGET_EXISTS");
        Assert.Equal(changed, await File.ReadAllBytesAsync(path));
        Assert.Empty(_folder.EnumerateFiles(".jalium-*.tmp"));

        async Task<string> Attempt()
        {
            try { await WorksSdk.UpgradeNativeAsync(latest, unavailable); return "success"; }
            catch (WorksSdkException error) { return error.Diagnostic.Code; }
        }
    }

    [Fact]
    public async Task RecoveryLoadsLegacyAndPreservesUnknownOrConflictingCheckpoints()
    {
        var path = P("recovery.json");
        const string stamp = "2023-06-01T12:00:00+00:00";
        var legacy = "{\"schemaVersion\":1,\"savedAt\":\"" + stamp + "\",\"originalPath\":null,\"title\":\"Budget\",\"revision\":7,\"document\":" + Model + "}";
        var original = await Write(path, legacy);
        await using var recovered = await WorksSdk.RecoverAsync(path);
        Assert.Equal(7, recovered.GetSnapshot().Revision);
        Assert.True(recovered.IsDirty);
        Assert.Equal(6d, Value(recovered));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Set(recovered, "5");
        var snapshot = recovered.GetSnapshot();
        var record = new RecoveryRecord(1, DateTimeOffset.UtcNow, null, "Budget", snapshot.Revision, snapshot.Document);
        await DocumentStore.WriteRecoveryAsync(path, record);
        var checkpoint = await File.ReadAllBytesAsync(path);
        using var json = JsonDocument.Parse(checkpoint);
        Assert.Equal(2, json.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(1, json.RootElement.GetProperty("modelSchemaVersion").GetInt32());
        Assert.Equal(8, json.RootElement.GetProperty("revision").GetInt64());
        await using var current = await WorksSdk.RecoverAsync(path);
        Assert.Equal(15d, Value(current));
        var conflict = await Assert.ThrowsAsync<NativeSchemaException>(() => DocumentStore.WriteRecoveryAsync(path, record with { Revision = 7 }));
        Assert.Equal(NativeSchemaFailure.RecoveryConflict, conflict.Failure);
        Assert.Equal(checkpoint, await File.ReadAllBytesAsync(path));
        var future = await Write(path, Encoding.UTF8.GetString(checkpoint).Replace("\"schemaVersion\":2", "\"schemaVersion\":17", StringComparison.Ordinal));
        var blocked = await Assert.ThrowsAsync<NativeSchemaException>(() => DocumentStore.WriteRecoveryAsync(path, record));
        Assert.Equal(NativeSchemaFailure.UnsupportedEnvelope, blocked.Failure);
        Assert.Equal(future, await File.ReadAllBytesAsync(path));
        Assert.Empty(_folder.EnumerateFiles(".jalium-*.tmp"));
    }

    private static string Legacy() => Marker + "{\n  \"schemaVersion\":1, \"document\":" + Model + "\n}\n";
    private static string Current(int envelope = 2, int modelVersion = 1, string model = Model) =>
        Marker + "{\"schemaVersion\":" + envelope + ",\"modelSchemaVersion\":" + modelVersion + ",\"model\":" + model + "}";
    private static JsonDocument ParsePackage(byte[] bytes) => JsonDocument.Parse(bytes.AsMemory(Marker.Length));
    private static async Task<byte[]> Write(string path, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await File.WriteAllBytesAsync(path, bytes);
        return bytes;
    }

    private static double Value(WorksSession session) => new WorkbookCalculation((WorkbookDocument)session.GetSnapshot().Document)
        .Value(Guid.Parse(SheetId), new(1, 0)).Number;

    private static void Set(WorksSession session, string value) =>
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "native-migration-test",
            [new SetCells(Guid.Parse(SheetId), ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(0, 0), new(value)))]));

    private string P(string name) => Path.Combine(_folder.FullName, name);
    public void Dispose() => _folder.Delete(recursive: true);
}
