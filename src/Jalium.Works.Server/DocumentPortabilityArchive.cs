using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed partial class DocumentArchive
{
    private const long MaximumPortabilityBytes = 96L * 1024 * 1024;
    private readonly SemaphoreSlim _portability = new(2, 2);
    private sealed record PortabilityTarget(Guid Id, ArchiveDocument? Document, bool? IsTrashed, ImmutableArray<RemoteShare> Permissions);

    internal async Task<FileStream> ExportPortabilityAsync(ServicePrincipal caller, RemotePortabilityRequest request,
        HttpContext context, ServiceAuditJournal journal, CancellationToken token)
    {
        if (request.DocumentIds.IsDefaultOrEmpty || request.DocumentIds.Length > RemotePortabilityRequest.MaximumDocuments ||
            request.DocumentIds.Any(id => id == Guid.Empty) || request.DocumentIds.Distinct().Count() != request.DocumentIds.Length)
            throw Invalid("请提供 1 到 8 个不同的文档标识。");
        var trace = ServiceAuditScope.GetTraceId(context) ?? throw new InvalidOperationException("缺少导出审计上下文。");
        if (!await _portability.WaitAsync(0, token))
            throw Error(429, "DOCUMENTS_BUSY", "可携带归档正在处理。", "请在其他导出完成后重试。", true);
        FileStream? bundle = null;
        bool handedOff = false;
        try
        {
            var targets = await Locked(async () =>
            {
                var plans = ImmutableArray.CreateBuilder<PortabilityTarget>(request.DocumentIds.Length);
                foreach (Guid id in request.DocumentIds)
                {
                    ArchiveDocument? document;
                    try { document = await ReadAsync(caller.TenantId, id, token); }
                    catch (Exception error) when (error is JsonException or InvalidDataException) { document = null; }
                    plans.Add(document is not null && RoleFor(document, caller) == RemoteDocumentRole.Owner
                        ? new(id, document, await IsFileTrashedAsync(caller.TenantId, id, token), ActivePermissions(document))
                        : new(id, null, null, []));
                }
                return plans.MoveToImmutable();
            }, token);

            Directory.CreateDirectory(_root);
            bundle = OpenPortabilityScratch(Path.Combine(_root, $".upload-{Guid.NewGuid():N}"));
            var results = ImmutableArray.CreateBuilder<RemotePortabilityDocument>(targets.Length);
            long remaining = MaximumPortabilityBytes;
            using (var zip = new ZipArchive(bundle, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var target in targets)
                {
                    token.ThrowIfCancellationRequested();
                    var prepared = await WritePortableDocumentAsync(zip, target, remaining, request.AllowLoss, token);
                    remaining -= prepared.Bytes;
                    results.Add(prepared.Document);
                }
                await using var manifest = zip.CreateEntry("manifest.json", CompressionLevel.Fastest).Open();
                await JsonSerializer.SerializeAsync(manifest, new RemotePortabilityManifest(1, trace, DateTimeOffset.UtcNow,
                    "EmbeddedInFiles", results.ToImmutable()), PortabilityProtocolJson.Default.RemotePortabilityManifest, token);
            }
            await bundle.FlushAsync(token);
            bundle.Position = 0;
            await VerifyPortabilityAccessAsync(caller, targets, results, context, journal, token);
            var output = bundle;
            context.Response.OnCompleted(() =>
            {
                _portability.Release();
                return Task.CompletedTask;
            });
            handedOff = true;
            bundle = null;
            return output;
        }
        finally
        {
            // The result owns the temporary ZIP handle after a successful handoff.
            try { if (bundle is not null) await bundle.DisposeAsync(); }
            finally { if (!handedOff) _portability.Release(); }
        }
    }

    private Task<bool> VerifyPortabilityAccessAsync(ServicePrincipal caller, ImmutableArray<PortabilityTarget> targets,
        ImmutableArray<RemotePortabilityDocument>.Builder results, HttpContext context, ServiceAuditJournal journal, CancellationToken token)
        => Locked(async () =>
        {
            foreach (var target in targets)
            {
                if (target.Document is not { } planned) continue;
                var live = await ReadAsync(caller.TenantId, target.Id, token);
                if (live is null || RoleFor(live, caller) != RemoteDocumentRole.Owner) throw Missing();
                if (live.Current.Revision != planned.Current.Revision || !ActivePermissions(live).SequenceEqual(target.Permissions)
                    || await IsFileTrashedAsync(caller.TenantId, target.Id, token) != target.IsTrashed)
                    throw Error(409, "REVISION_CONFLICT", "导出期间文档或权限已改变。", "重新生成可携带归档。", true);
            }
            foreach (var result in results)
            {
                if (result.CurrentRevision is not { } revision) continue;
                if (results.Count == 1) ServiceAuditScope.SetResource(context, result.DocumentId, revision);
                await ServiceAuditScope.RecordPortabilityAsync(context, journal, result, token);
            }
            return true;
        }, token);

    private async Task<(RemotePortabilityDocument Document, long Bytes)> WritePortableDocumentAsync(ZipArchive zip,
        PortabilityTarget target, long available, bool allowLoss, CancellationToken token)
    {
        if (target.Document is not { } record)
            return (new(target.Id, null, null, null, null, null, null, null, null, [],
                [Omission(RemotePortabilityPart.Document, RemotePortabilityOmissionCode.Unavailable)]), 0);

        var omissions = ImmutableArray.CreateBuilder<RemotePortabilityOmission>();
        long remaining = available;
        string prefix = $"documents/{record.Id:N}";
        var originalVersion = record.Versions[0].Public;
        var currentVersion = record.Current;
        var original = await AddSnapshotAsync(zip, record, originalVersion, prefix + "/original", RemotePortabilityPart.Original,
            remaining, omissions, token);
        remaining -= original?.Bytes ?? 0;
        RemotePortabilityFile? current;
        if (original is not null && originalVersion.Sha256 == currentVersion.Sha256 && originalVersion.Format == currentVersion.Format)
            current = original with { Revision = currentVersion.Revision };
        else
        {
            current = await AddSnapshotAsync(zip, record, currentVersion, prefix + "/current", RemotePortabilityPart.Current,
                remaining, omissions, token);
            remaining -= current?.Bytes ?? 0;
        }

        RemotePortabilityFile? standard = current;
        if (current?.Format == DocumentFormat.Works)
        {
            standard = await AddStandardAsync(zip, record, prefix + "/current", remaining, allowLoss, omissions, token);
            remaining -= standard?.Bytes ?? 0;
        }
        else if (current is null)
        {
            omissions.Add(Omission(RemotePortabilityPart.CurrentStandard,
                omissions.First(omission => omission.Part == RemotePortabilityPart.Current).Code));
        }
        if (record.Versions.Length > 2)
            omissions.Add(Omission(RemotePortabilityPart.IntermediateHistory, RemotePortabilityOmissionCode.OutsideScope));

        return (new(target.Id, record.Name, record.Kind, record.Owner, currentVersion.Revision, target.IsTrashed,
            original, current, standard, target.Permissions, omissions.ToImmutable()), available - remaining);
    }

    private async Task<RemotePortabilityFile?> AddSnapshotAsync(ZipArchive zip, ArchiveDocument document, RemoteDocumentVersion version,
        string entry, RemotePortabilityPart part, long remaining, ImmutableArray<RemotePortabilityOmission>.Builder omissions, CancellationToken token)
    {
        if (version.Bytes < 0 || !Enum.IsDefined(version.Format))
        {
            omissions.Add(Omission(part, RemotePortabilityOmissionCode.IntegrityFailed));
            return null;
        }
        if (version.Bytes > remaining)
        {
            omissions.Add(Omission(part, RemotePortabilityOmissionCode.SizeBudget));
            return null;
        }

        FileStream input;
        try { input = File.OpenRead(Blob(document, version.Sha256)); }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            omissions.Add(Omission(part, RemotePortabilityOmissionCode.ArtifactMissing));
            return null;
        }
        await using var source = input;
        if (source.Length != version.Bytes ||
            !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(source, token)), version.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            omissions.Add(Omission(part, RemotePortabilityOmissionCode.IntegrityFailed));
            return null;
        }
        source.Position = 0;
        return await AddPortabilityFileAsync(zip, entry, source, version.Revision, version.Format, version.Sha256, [], token);
    }

    private async Task<RemotePortabilityFile?> AddStandardAsync(ZipArchive zip, ArchiveDocument record, string entry,
        long remaining, bool allowLoss, ImmutableArray<RemotePortabilityOmission>.Builder omissions, CancellationToken token)
    {
        const RemotePortabilityPart part = RemotePortabilityPart.CurrentStandard;
        if (remaining == 0)
        {
            omissions.Add(Omission(part, RemotePortabilityOmissionCode.SizeBudget));
            return null;
        }
        var format = record.Kind switch
        {
            DocumentKind.Text => DocumentFormat.Docx,
            DocumentKind.Workbook => DocumentFormat.Xlsx,
            DocumentKind.Presentation => DocumentFormat.Pptx,
            _ => (DocumentFormat?)null
        };
        if (format is null)
        {
            omissions.Add(Omission(part, RemotePortabilityOmissionCode.Unsupported));
            return null;
        }
        try
        {
            await using var session = await OpenAsync(Blob(record, record.Current.Sha256), record.Current.Name, true, token);
            var preview = session.PreviewSave(format.Value);
            if (preview.RequiresConfirmation && !allowLoss)
            {
                omissions.Add(new(part, RemotePortabilityOmissionCode.LossBlocked, CompatibilityCodes(preview)));
                return null;
            }
            await using var converted = OpenPortabilityScratch(Path.Combine(_root, $".upload-{Guid.NewGuid():N}"));
            var receipt = await session.SaveCopyAsync(converted, format.Value, allowLoss, token);
            if (converted.Length > remaining)
            {
                omissions.Add(Omission(part, RemotePortabilityOmissionCode.SizeBudget));
                return null;
            }
            converted.Position = 0;
            return await AddPortabilityFileAsync(zip, entry, converted, record.Current.Revision, format.Value, receipt.Sha256,
                CompatibilityCodes(receipt.Preview), token);
        }
        catch (WorksSdkException error) when (error.Diagnostic.Code is "EXPORT_LOSS_BLOCKED" or "FORMAT_UNSUPPORTED" or
                   "FEATURE_UNSUPPORTED" or "DOCUMENT_CORRUPT" or "RESOURCE_LIMIT" or "SOURCE_NOT_FOUND")
        {
            var code = error.Diagnostic.Code switch
            {
                "EXPORT_LOSS_BLOCKED" => RemotePortabilityOmissionCode.LossBlocked,
                "DOCUMENT_CORRUPT" => RemotePortabilityOmissionCode.IntegrityFailed,
                "RESOURCE_LIMIT" => RemotePortabilityOmissionCode.SizeBudget,
                "SOURCE_NOT_FOUND" => RemotePortabilityOmissionCode.ArtifactMissing,
                _ => RemotePortabilityOmissionCode.Unsupported
            };
            omissions.Add(Omission(part, code));
            return null;
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            omissions.Add(Omission(part, RemotePortabilityOmissionCode.ArtifactMissing));
            return null;
        }
    }

    private static async Task<RemotePortabilityFile> AddPortabilityFileAsync(ZipArchive zip, string stem, FileStream source,
        long revision, DocumentFormat format, string digest, ImmutableArray<string> compatibility, CancellationToken token)
    {
        string name = stem + DocumentStore.Extension(format);
        await using var output = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
        await source.CopyToAsync(output, token);
        return new(name, revision, format, source.Length, digest, compatibility);
    }

    private static ImmutableArray<string> CompatibilityCodes(SavePreview preview) => preview.Notices.Select(notice => notice.Code)
        .Where(code => code is { Length: > 0 and <= 64 } && code.All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_'))
        .Distinct(StringComparer.Ordinal).Order().Take(64).ToImmutableArray();

    private static RemotePortabilityOmission Omission(RemotePortabilityPart part, RemotePortabilityOmissionCode code) => new(part, code, []);

    private static ImmutableArray<RemoteShare> ActivePermissions(ArchiveDocument document)
    {
        var time = DateTimeOffset.UtcNow;
        return document.Shares.Values.Where(grant => grant.ExpiresAt is null || grant.ExpiresAt > time)
            .OrderBy(grant => grant.SubjectId).ToImmutableArray();
    }

    private static FileStream OpenPortabilityScratch(string path)
    {
        var settings = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose
        };
        if (!OperatingSystem.IsWindows())
            settings.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, settings);
    }
}
