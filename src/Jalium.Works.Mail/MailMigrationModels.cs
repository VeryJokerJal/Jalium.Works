using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Mail;

[JsonConverter(typeof(JsonStringEnumConverter<MailMigrationStatus>))]
public enum MailMigrationStatus { Imported, Duplicate, Quarantined, Unsupported, Failed }

/// <summary>File and item numbers are one-based. A locator identifies a source envelope offset or node, never an extracted path.</summary>
public sealed record MailMigrationItem(int FileNumber, string FileName, int ItemNumber, string Locator,
    MailMigrationStatus Status, string Detail, string? MessageId = null);

/// <summary>Quarantine is logical. Rejected data remains at its original location and is not copied into the mailbox.</summary>
public sealed record MailMigrationReport(ImmutableArray<MailMigrationItem> Items, bool Cancelled, bool LimitReached)
{
    public int Imported => Count(MailMigrationStatus.Imported);
    public int Duplicate => Count(MailMigrationStatus.Duplicate);
    public int Quarantined => Count(MailMigrationStatus.Quarantined);
    public int Unsupported => Count(MailMigrationStatus.Unsupported);
    public int Failed => Count(MailMigrationStatus.Failed);
    private int Count(MailMigrationStatus status) => Items.Count(item => item.Status == status);

    public Task WriteJsonAsync(Stream output, CancellationToken cancellationToken = default) =>
        JsonSerializer.SerializeAsync(output, this, MailMigrationJson.Default.MailMigrationReport, cancellationToken);
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(MailMigrationReport))]
internal sealed partial class MailMigrationJson : JsonSerializerContext;
