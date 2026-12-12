using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;

namespace Jalium.Works.Sdk;

internal enum DisplayLaunch { Automatic, PreferSoftware, SoftwareOnce, Environment }

/// <summary>Small startup record. Keep it independent of the recent document list and the recovery folder.</summary>
internal sealed record WorksDisplayProfile
{
    internal const int MaxEntries = 12;
    internal const int MaxBytes = 16 * 1024;
    public bool PreferSoftware { get; init; }
    public bool SoftwareOnce { get; init; }
    public ImmutableArray<WorksDisplayIncident> History { get; init; } = [];

    internal DisplayLaunch ChooseLaunch(string? backend) => backend?.Trim().ToLowerInvariant() switch
    {
        null or "" or "auto" or "default" => PreferSoftware ? DisplayLaunch.PreferSoftware :
            SoftwareOnce ? DisplayLaunch.SoftwareOnce : DisplayLaunch.Automatic,
        _ => DisplayLaunch.Environment
    };

    internal WorksDisplayProfile WithSoftware(bool enabled) => this with { PreferSoftware = enabled, SoftwareOnce = false };

    internal WorksDisplayProfile Record(WorksDisplayIncident change, DisplayLaunch launch)
    {
        if (change.Change == WorksDisplayChange.Started)
        {
            // Consume a one-shot fallback only once the replacement process has a working software target.
            return SoftwareOnce && launch == DisplayLaunch.SoftwareOnce && change.After == WorksDisplayBackend.Software
                ? this with { SoftwareOnce = false } : this;
        }
        return this with
        {
            SoftwareOnce = SoftwareOnce || change.Change == WorksDisplayChange.Unavailable &&
                launch == DisplayLaunch.Automatic && !PreferSoftware && change.Before != WorksDisplayBackend.Software,
            History = [change, .. History.Take(MaxEntries - 1)]
        };
    }

    internal static WorksDisplayProfile Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return new();
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > MaxBytes) return new();
            var data = new byte[(int)file.Length];
            file.ReadExactly(data);
            var profile = JsonSerializer.Deserialize(data, DisplayProfileJson.Default.WorksDisplayProfile);
            if (profile is null) return new();
            return profile with
            {
                SoftwareOnce = profile.SoftwareOnce && !profile.PreferSoftware,
                History = profile.History.IsDefault ? [] :
                    [.. profile.History.Where(x => x is { IsValid: true }).Take(MaxEntries)]
            };
        }
        catch (Exception e) when (e is JsonException or UnauthorizedAccessException or IOException)
        {
            return new();
        }
    }

    internal Task WriteAsync(string path)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(this, DisplayProfileJson.Default.WorksDisplayProfile);
        if (data.Length > MaxBytes) throw new InvalidDataException("显示记录超出大小限制。");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        return AtomicFile.WriteAsync(path, data, true);
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    GenerationMode = JsonSourceGenerationMode.Metadata, MaxDepth = 8)]
[JsonSerializable(typeof(WorksDisplayProfile))]
internal sealed partial class DisplayProfileJson : JsonSerializerContext;
