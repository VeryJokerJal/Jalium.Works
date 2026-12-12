using System.Collections.Immutable;
using System.Text.Json;
using Jalium.Works.Sdk;

namespace Jalium.Works.Tests;

public sealed class AdministrationTests
{
    private static RemoteAdministration Snapshot()
    {
        var admin = Guid.NewGuid();
        var max = new RemoteTenantPolicy(12, 100, 20, true, true, []);
        var policy = max with { ActiveJobs = 6 };
        return new(Guid.NewGuid(), admin, DateTimeOffset.UtcNow, "1.0", true, 2, 3, 2, 0, 0,
            new(2, 2, 5, 1, 0, 123, []), max, policy,
            [new(1, DateTimeOffset.UtcNow, admin, Guid.NewGuid(), Guid.NewGuid(), null, policy),
             new(0, DateTimeOffset.UnixEpoch, Guid.Empty, Guid.Empty, Guid.Empty, null, max)],
            [new(admin, "运营", true), new(Guid.NewGuid(), "编辑", false), new(Guid.NewGuid(), null, false)], []);
    }

    [Fact]
    public void PreparedChangesAreBoundToTheShownOrganizationAndRevision()
    {
        var board = Snapshot();
        var key = Guid.NewGuid();
        var next = board.EffectivePolicy with { SuspendedMembers = [board.Members[1].Id], JobsEnabled = false };
        var request = board.PrepareChange(next, key);
        Assert.Equal(key, request.RequestId);
        Assert.Equal(board.TenantId, request.TenantId);
        Assert.Equal(1, request.BaseRevision);
        Assert.Null(request.RestoreRevision);
        Assert.True(board.EffectivePolicy.JobsEnabled);
        Assert.Empty(board.EffectivePolicy.SuspendedMembers);
        var json = JsonSerializer.SerializeToUtf8Bytes(request, WorksProtocolJson.Default.RemotePolicyChange);
        var copy = JsonSerializer.Deserialize(json, WorksProtocolJson.Default.RemotePolicyChange);
        Assert.True(next.Equivalent(copy!.Policy!));
        Assert.Throws<ArgumentException>(() => board.PrepareChange(next, Guid.Empty));
        Assert.Throws<ArgumentException>(() => board.PrepareChange(board.EffectivePolicy, key));
    }

    [Fact]
    public void InvalidLimitsMissingSwitchesAndForeignSubjectsCannotBeApproved()
    {
        var board = Snapshot();
        var policy = board.EffectivePolicy;
        void Deny(RemoteTenantPolicy next) => Assert.Throws<ArgumentException>(() => board.PrepareChange(next, Guid.NewGuid()));
        Deny(policy with { JobStorageMiB = 101 });
        Deny(policy with { UploadStorageMiB = 0 });
        Deny(policy with { ActiveJobs = 13 });
        Deny(policy with { SuspendedMembers = default });
        Deny(policy with { SuspendedMembers = [board.SubjectId] });
        Deny(policy with { SuspendedMembers = [Guid.NewGuid()] });
        Deny(policy with { SuspendedMembers = [board.Members[1].Id, board.Members[1].Id] });
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(
            """{"baseRevision":1,"policy":{"activeJobs":1}}""", WorksProtocolJson.Default.RemotePolicyChange));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize(
            """{"baseRevision":1,"administrator":true}""", WorksProtocolJson.Default.RemotePolicyChange));
    }

    [Fact]
    public void RestoreReferencesAnExistingVersionAndRechecksTheCurrentDeploymentCeiling()
    {
        var board = Snapshot();
        var request = board.PrepareRestore(0, Guid.NewGuid());
        Assert.Null(request.Policy);
        Assert.Equal(0L, request.RestoreRevision);
        Assert.Equal(1, request.BaseRevision);
        Assert.Equal(board.TenantId, request.TenantId);
        Assert.Throws<ArgumentOutOfRangeException>(() => board.PrepareRestore(1, Guid.NewGuid()));
        Assert.Throws<ArgumentOutOfRangeException>(() => board.PrepareRestore(-1, Guid.NewGuid()));
        var lowered = board with { Ceiling = board.Ceiling with { ActiveJobs = 8 } };
        Assert.Throws<ArgumentException>(() => lowered.PrepareRestore(0, Guid.NewGuid()));
    }

    [Fact]
    public void MemberOrderDoesNotChangeTheMeaningOfARequest()
    {
        var board = Snapshot();
        var members = ImmutableArray.Create(board.Members[1].Id, board.Members[2].Id);
        var a = board.EffectivePolicy with { SuspendedMembers = members };
        var b = a with { SuspendedMembers = [.. members.Reverse()] };
        Assert.True(a.Equivalent(b));
        Assert.False(a.Equivalent(b with { UploadsEnabled = false }));
        Assert.False(a.Equivalent(b with { SuspendedMembers = [] }));
        Assert.False(a.Equivalent(b with { SuspendedMembers = default }));
    }
}
