using System.Net.Http.Headers;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

// The verification harness supplies a fresh, isolated tenant. Normal sample runs do not change any policies.
internal static class AdministrationExample
{
    internal static async Task VerifyAsync(WorksDocumentClient owner, WorksJobClient jobs, Uri endpoint,
        Guid tenant, Guid memberId, string memberToken, CancellationToken token)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = endpoint };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", memberToken);
        var member = new WorksDocumentClient(http);
        var baseline = await owner.GetAdministrationAsync(token);
        if (baseline.TenantId != tenant || baseline.Revision != 0 || baseline.Members.Length != 2 ||
            !baseline.Members.Any(m => m.Id == memberId && !m.Administrator) || baseline.Queue.Completed == 0 ||
            baseline.Queue.ReservedBytes <= 0 || !baseline.WorkerAvailable || baseline.Activity.Any(e => !baseline.Members.Any(m => m.Id == e.ActorId)))
            throw new InvalidDataException("Unexpected administration sample scope.");
        var initial = baseline.EffectivePolicy;
        var limited = initial with { JobStorageMiB = 1, UploadStorageMiB = 1, ActiveJobs = 1, SuspendedMembers = [memberId] };
        var request = new RemotePolicyChange(tenant, Guid.NewGuid(), baseline.Revision, limited);
        await Rejected("ADMIN_REQUIRED", () => member.GetAdministrationAsync(token));
        await Rejected("ADMIN_REQUIRED", () => member.ApplyPolicyAsync(request, token));
        await Rejected("PERMISSION_DENIED", () => owner.ApplyPolicyAsync(request with { TenantId = Guid.NewGuid() }, token));
        await Rejected("INVALID_ARGUMENT", () => owner.ApplyPolicyAsync(request with { Policy = limited with { ActiveJobs = initial.ActiveJobs + 1 } }, token));
        await Rejected("INVALID_ARGUMENT", () => owner.ApplyPolicyAsync(request with { Policy = limited with { SuspendedMembers = [baseline.SubjectId] } }, token));
        var first = await owner.ApplyPolicyAsync(request, token);
        var repeated = await owner.ApplyPolicyAsync(request, token);
        if (first.Revision != 1 || first.TraceId == Guid.Empty || first.TraceId != repeated.TraceId || first.ActorId != baseline.SubjectId)
            throw new InvalidDataException("A policy retry created another change.");
        await Rejected("IDEMPOTENCY_CONFLICT", () => owner.ApplyPolicyAsync(request with { Policy = initial }, token));
        await Rejected("REVISION_CONFLICT", () => owner.ApplyPolicyAsync(request with { RequestId = Guid.NewGuid() }, token));

        RemoteBeginDocumentUpload Upload(long bytes) => new(Guid.NewGuid(), new("budget.txt", bytes, new string('A', 64)));
        await Rejected("POLICY_DENIED", () => member.BeginUploadAsync(Upload(100), token));
        await Rejected("UPLOAD_QUOTA", () => owner.BeginUploadAsync(Upload(2 * 1024 * 1024), token));
        using var input = new MemoryStream("quota test"u8.ToArray());
        await Rejected("JOB_TENANT_STORAGE_LIMIT", () => jobs.SubmitAsync(input, "quota.txt", DocumentFormat.Pdf,
            Guid.NewGuid(), cancellationToken: token));
        var pending = Upload(1234);
        var reservation = await owner.BeginUploadAsync(pending, token);
        try
        {
            var changed = await owner.GetAdministrationAsync(token);
            if (changed.EffectivePolicy.ActiveJobs != 1 || changed.UploadReservedBytes != 1234 || changed.PendingUploads != 1 ||
                !changed.Activity.Any(a => a.TraceId == first.TraceId && a.Status == 200 && a.Revision == 1) ||
                !changed.Activity.Any(a => a.Status == 403 && a.ActorId == memberId && a.DiagnosticCode == "ADMIN_REQUIRED"))
                throw new InvalidDataException("Administration counters or redacted audit events are missing.");
            var pause = new RemotePolicyChange(tenant, Guid.NewGuid(), first.Revision,
                initial with { JobsEnabled = false, UploadsEnabled = false });
            var second = await owner.ApplyPolicyAsync(pause, token);
            if ((await owner.BeginUploadAsync(pending, token)).Id != reservation.Id)
                throw new InvalidDataException("An existing upload reservation was lost.");
            await Rejected("POLICY_DENIED", () => owner.BeginUploadAsync(Upload(100), token));
            using var paused = new MemoryStream("paused"u8.ToArray());
            await Rejected("POLICY_DENIED", () => jobs.SubmitAsync(paused, "paused.txt", DocumentFormat.Pdf,
                Guid.NewGuid(), cancellationToken: token));
            var restored = await owner.ApplyPolicyAsync(new(tenant, Guid.NewGuid(), second.Revision, RestoreRevision: 0), token);
            if (restored is not { Revision: 3, RestoredFrom: 0 } || !restored.Policy.JobsEnabled || !restored.Policy.UploadsEnabled ||
                restored.Policy.JobStorageMiB != initial.JobStorageMiB || !restored.Policy.SuspendedMembers.IsEmpty)
                throw new InvalidDataException("The rollback failed to publish the original limits as a new revision.");
        }
        finally { await owner.CancelUploadAsync(reservation.Id, CancellationToken.None); }
        var available = await member.BeginUploadAsync(Upload(100), token);
        await member.CancelUploadAsync(available.Id, token);
        var sharedBase = await owner.GetAdministrationAsync(token);
        async Task<RemotePolicyRevision?> RaceAsync(int cap)
        {
            var next = sharedBase.PrepareChange(initial with { ActiveJobs = cap }, Guid.NewGuid());
            try { return await owner.ApplyPolicyAsync(next, token); }
            catch (WorksSdkException error) when (error.Diagnostic.Code == "REVISION_CONFLICT") { return null; }
        }
        var competing = await Task.WhenAll(RaceAsync(2), RaceAsync(3));
        var committed = competing.Single(change => change is not null)!;
        var winner = await owner.GetAdministrationAsync(token);
        if (winner.Revision != 4 || winner.History.Length != 5 || winner.History[0].TraceId != committed.TraceId ||
            winner.EffectivePolicy.ActiveJobs != committed.Policy.ActiveJobs)
            throw new InvalidDataException("Concurrent policy writes did not settle on one revision.");
        await owner.ApplyPolicyAsync(winner.PrepareRestore(0, Guid.NewGuid()), token);
        Console.WriteLine("WORKS_ADMINISTRATION_CONCURRENCY_OK");
        Console.WriteLine("WORKS_ADMINISTRATION_SDK_OK");
    }

    private static async Task Rejected(string code, Func<Task> action)
    {
        try { await action(); }
        catch (WorksSdkException error) when (error.Diagnostic.Code == code) { return; }
        throw new InvalidDataException($"Expected {code}.");
    }
}
