using System.Collections.Immutable;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal sealed record ServicePrincipal(Guid TenantId, Guid SubjectId);
internal sealed record SharedCapacityPolicy(int Editors, int Viewers, int WritesPerMinute, int IdleSeconds);

internal sealed class ServiceConfiguration
{
    private readonly Dictionary<string, ServicePrincipal> _principals;
    internal required DeviceSessions Devices { get; init; }
    internal OrganizationIdentity? Identity { get; private init; }
    private HashSet<string> ConversionKeys { get; init; } = new(StringComparer.Ordinal);
    private readonly Dictionary<(Guid Tenant, Guid Subject), string?> _subjects;
    private HashSet<(Guid Tenant, Guid Subject)> Administrators { get; init; } = [];
    private ServiceAdministration? _administration;
    internal ServiceAdministration Administration => LazyInitializer.EnsureInitialized(ref _administration, () => new ServiceAdministration(this));
    internal bool CanAdminister(ServicePrincipal principal) => Administrators.Contains((principal.TenantId, principal.SubjectId));
    internal ImmutableArray<RemoteServiceMember> Members(Guid tenant) =>
        [.. _subjects.Where(x => x.Key.Tenant == tenant)
            .Select(x => new RemoteServiceMember(x.Key.Subject, x.Value, Administrators.Contains(x.Key)))
            .OrderByDescending(x => x.Administrator).ThenBy(x => x.DisplayName, StringComparer.Ordinal).ThenBy(x => x.Id)];
    private readonly Dictionary<DocumentKind, SharedCapacityPolicy> _sharedCapacity;
    public string Root { get; }
    public string Worker { get; }
    public int Parallelism { get; }
    internal long UploadStoreBytes { get; }
    internal long UploadTenantBytes { get; }
    internal long JobStoreBytes { get; private init; }
    internal long JobTenantBytes { get; private init; }
    internal long JobOutputBytes { get; private init; }
    internal int JobTenantActive { get; private init; }
    internal TimeSpan JobCpuBudget { get; private init; }
    internal long JobMemoryBytes { get; private init; }

    private ServiceConfiguration(string root, string worker, int parallelism, Dictionary<string, ServicePrincipal> principals,
        Dictionary<(Guid Tenant, Guid Subject), string?> subjects, long uploadStoreBytes, long uploadTenantBytes,
        Dictionary<DocumentKind, SharedCapacityPolicy> sharedCapacity)
    {
        Root = root;
        Worker = worker;
        Parallelism = parallelism;
        _principals = principals;
        _subjects = subjects;
        _sharedCapacity = sharedCapacity;
        UploadStoreBytes = uploadStoreBytes;
        UploadTenantBytes = Math.Min(uploadTenantBytes, uploadStoreBytes);
    }

    internal static ServiceConfiguration Load(IConfiguration values)
    {
        string Require(string name) => values[name] is { Length: > 0 } value ? value
            : throw new InvalidOperationException($"请设置 {name}。");
        string authPath = Path.GetFullPath(Require("JALIUM_WORKS_SERVICE_KEYS"));
        var worker = Path.GetFullPath(Require("JALIUM_WORKS_WORKER"));
        if (!File.Exists(worker))
            throw new InvalidOperationException("找不到转换工作进程。请检查 JALIUM_WORKS_WORKER。");
        var root = Path.GetFullPath(Require("JALIUM_WORKS_SERVICE_DATA"));
        var entries = ReadKeyEntries(authPath);
        var principals = entries.Where(entry => entry.TokenSha256 is not null).ToDictionary(entry => entry.TokenSha256!.ToUpperInvariant(),
            entry => new ServicePrincipal(entry.TenantId, entry.SubjectId), StringComparer.Ordinal);
        var subjects = entries.GroupBy(entry => (entry.TenantId, entry.SubjectId))
            .ToDictionary(group => group.Key, group => group.Select(entry => entry.DisplayName).FirstOrDefault(name => name is not null));
        int concurrency = int.TryParse(values["JALIUM_WORKS_WORKERS"], out var budget) ? Math.Clamp(budget, 1, 4) : 2;
        long Mebibytes(string name, int fallback) =>
            (int.TryParse(values[name], out int amount) ? Math.Clamp(amount, 1, 4096) : fallback) * 1024L * 1024;
        int JobLimit(string name, int fallback, int min, int max)
        {
            if (values[name] is not { } value) return fallback;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int amount) || amount < min || amount > max)
                throw new InvalidOperationException($"请将 {name} 设置为 {min} 至 {max}。");
            return amount;
        }

        const long mib = 1024 * 1024;
        int sessionMinutes = JobLimit("JALIUM_WORKS_SESSION_MINUTES", 720, 1, 1440);
        int accessMinutes = JobLimit("JALIUM_WORKS_ACCESS_MINUTES", 15, 1, 60);
        long jobStoreBytes = JobLimit("JALIUM_WORKS_JOB_STORE_MIB", 8192, 1, 65_536) * mib;
        return new ServiceConfiguration(root, worker, concurrency, principals, subjects,
            Mebibytes("JALIUM_WORKS_UPLOAD_STORE_MIB", 768), Mebibytes("JALIUM_WORKS_UPLOAD_TENANT_MIB", 256),
            ReadSharedCapacity(values))
        {
            Devices = new(TimeProvider.System, TimeSpan.FromMinutes(accessMinutes), TimeSpan.FromMinutes(sessionMinutes)),
            Identity = OrganizationIdentity.Load(values["JALIUM_WORKS_IDENTITY"], entries),
            ConversionKeys = entries.Where(entry => entry.ConversionOnly).Select(entry => entry.TokenSha256!.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal),
            Administrators = entries.Where(entry => entry.Administrator).Select(entry => (entry.TenantId, entry.SubjectId)).ToHashSet(),
            JobStoreBytes = jobStoreBytes,
            JobTenantBytes = Math.Min(jobStoreBytes, JobLimit("JALIUM_WORKS_JOB_TENANT_MIB", 2048, 1, 65_536) * mib),
            JobOutputBytes = JobLimit("JALIUM_WORKS_JOB_OUTPUT_KIB", 98_304, 1, 98_304) * 1024L,
            JobTenantActive = JobLimit("JALIUM_WORKS_JOB_TENANT_ACTIVE", 24, 1, 64),
            JobCpuBudget = TimeSpan.FromSeconds(JobLimit("JALIUM_WORKS_JOB_CPU_SECONDS", 120, 1, 3600)),
            JobMemoryBytes = JobLimit("JALIUM_WORKS_JOB_MEMORY_MIB", 1024, 8, 8192) * mib
        };
    }

    internal SharedCapacityPolicy? SharedCapacityFor(DocumentKind kind) => _sharedCapacity.GetValueOrDefault(kind);

    private static Dictionary<DocumentKind, SharedCapacityPolicy> ReadSharedCapacity(IConfiguration values)
    {
        const string prefix = "JALIUM_WORKS_SHARED_CAPACITY";
        var settings = values.GetSection(prefix);
        if (settings.Value is not null)
            throw new InvalidOperationException($"请按文档类型配置 {prefix}。");
        var result = new Dictionary<DocumentKind, SharedCapacityPolicy>();
        foreach (var section in settings.GetChildren())
        {
            if (!Enum.GetNames<DocumentKind>().Contains(section.Key, StringComparer.OrdinalIgnoreCase) ||
                !Enum.TryParse<DocumentKind>(section.Key, ignoreCase: true, out var kind) ||
                section.Value is not null || section.GetChildren().Any(setting => setting.Key.ToUpperInvariant() is not
                    ("EDITORS" or "VIEWERS" or "WRITESPERMINUTE" or "IDLESECONDS") || setting.Value is null))
                throw new InvalidOperationException($"共享容量配置无效。请检查 {prefix}__{section.Key}。");

            int editors = CapacityValue(section, "Editors", 8, 0, 64);
            int viewers = CapacityValue(section, "Viewers", 32, 0, 256);
            if (editors == 0 && viewers == 0)
                throw new InvalidOperationException($"共享容量需要至少一个会话席位。请检查 {prefix}__{section.Key}。");

            result.Add(kind, new(editors, viewers, CapacityValue(section, "WritesPerMinute", 60, 1, 6000),
                CapacityValue(section, "IdleSeconds", 90, 10, 900)));
        }
        return result;
    }

    private static int CapacityValue(IConfigurationSection section, string name, int fallback, int min, int max)
    {
        if (section[name] is not { } raw) return fallback;
        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
            throw new InvalidOperationException($"请将 {section.Path.Replace(":", "__", StringComparison.Ordinal)}__{name} 设置为 {min} 至 {max}。");
        return value;
    }

    internal static KeyEntry[] ReadKeyEntries(string authPath)
    {
        if (new FileInfo(authPath).Length > 1024 * 1024)
            throw new InvalidOperationException("服务密钥清单超过大小预算。");
        KeyEntry[]? entries;
        try { entries = JsonSerializer.Deserialize(File.ReadAllText(authPath), ServiceJson.Default.KeyEntryArray); }
        catch (JsonException) { throw new InvalidOperationException("服务密钥清单格式无效。请仅提供租户、调用方和令牌摘要。"); }
        if (entries is null || entries.Length is < 1 or > 500)
            throw new InvalidOperationException("服务密钥清单为空或超过数量预算。");
        var digests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<(Guid Tenant, Guid Subject), string>();
        var roles = new Dictionary<(Guid Tenant, Guid Subject), (bool Administrator, bool ConversionOnly, string? ExternalSubject)>();
        var external = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry is null || entry.TenantId == Guid.Empty || entry.SubjectId == Guid.Empty ||
                (entry.TokenSha256 is null) == (entry.ExternalSubject is null) ||
                entry.TokenSha256 is { } hex && (hex.Length != 64 || !hex.All(Uri.IsHexDigit) || !digests.Add(hex)) ||
                entry.ExternalSubject is { } sub && (sub.Length is < 1 or > 256 || sub.Trim() != sub || sub.Any(char.IsControl) || !external.Add(sub)) ||
                entry.ConversionOnly && (entry.Administrator || entry.TokenSha256 is null))
                throw new InvalidOperationException("服务密钥清单包含无效或重复的条目。");
            var identity = (entry.TenantId, entry.SubjectId);
            var grants = (entry.Administrator, entry.ConversionOnly, entry.ExternalSubject);
            if (roles.TryGetValue(identity, out var role) && role != grants)
                throw new InvalidOperationException("同一账户的登录方式或权限配置不一致。");
            roles[identity] = grants;
            if (entry.DisplayName is { } name)
            {
                var subject = (entry.TenantId, entry.SubjectId);
                if (name.Length is < 1 or > 100 || name.Trim() != name || name.Any(char.IsControl) ||
                    names.TryGetValue(subject, out var prior) && prior != name)
                    throw new InvalidOperationException("账户显示名过长、含控制字符或与同账户的其他令牌条目不一致。");
                names[subject] = name;
            }
        }
        return entries;
    }

    internal static string? CredentialDigest(HttpRequest request)
    {
        if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var header) ||
            !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || header.Parameter is not { Length: >= 32 and <= 240 } value)
            return null;
        return DeviceSessions.Digest(value);
    }

    internal ServicePrincipal? Authenticate(HttpContext context)
    {
        if (CredentialDigest(context.Request) is not { } digest) return null;
        if (_principals.TryGetValue(digest, out var principal))
        {
            if (ConversionKeys.Contains(digest) &&
                context.GetEndpoint()?.Metadata.GetMetadata<ServiceAuditOperation>()?.Value is not
                    (RemoteServiceOperation.SubmitJob or RemoteServiceOperation.ReadJob or RemoteServiceOperation.CancelJob or
                     RemoteServiceOperation.RetryJob or RemoteServiceOperation.ReplayJob or RemoteServiceOperation.DownloadJob))
                throw ConversionQueue.Failure(403, "JOB_ACCOUNT_ONLY", "此凭据仅可操作转换与验证作业。", "请使用个人账户登录。");
            return principal;
        }
        var device = Devices.Authenticate(digest, out var id);
        if (id.HasValue) SessionRoutes.SetDevice(context, id.Value);
        return device;
    }

    internal bool ContainsSubject(Guid tenant, Guid subject) => _subjects.ContainsKey((tenant, subject));

    internal string? DisplayName(Guid tenant, Guid subject) => _subjects.GetValueOrDefault((tenant, subject));

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record KeyEntry(Guid TenantId, Guid SubjectId, string? TokenSha256 = null, string? DisplayName = null,
        bool Administrator = false, bool ConversionOnly = false, string? ExternalSubject = null);
}
