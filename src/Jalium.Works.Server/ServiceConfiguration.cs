using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jalium.Works.Server;

internal sealed record ServicePrincipal(Guid TenantId, Guid SubjectId);

internal sealed class ServiceConfiguration
{
    private readonly Dictionary<string, ServicePrincipal> _principals;
    private readonly Dictionary<(Guid Tenant, Guid Subject), string?> _subjects;
    public string Root { get; }
    public string Worker { get; }
    public int Parallelism { get; }
    internal long UploadStoreBytes { get; }
    internal long UploadTenantBytes { get; }

    private ServiceConfiguration(string root, string worker, int parallelism, Dictionary<string, ServicePrincipal> principals,
        Dictionary<(Guid Tenant, Guid Subject), string?> subjects, long uploadStoreBytes, long uploadTenantBytes)
    {
        Root = root;
        Worker = worker;
        Parallelism = parallelism;
        _principals = principals;
        _subjects = subjects;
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
        var principals = entries.ToDictionary(entry => entry.TokenSha256.ToUpperInvariant(),
            entry => new ServicePrincipal(entry.TenantId, entry.SubjectId), StringComparer.Ordinal);
        var subjects = entries.GroupBy(entry => (entry.TenantId, entry.SubjectId))
            .ToDictionary(group => group.Key, group => group.Select(entry => entry.DisplayName).FirstOrDefault(name => name is not null));
        int concurrency = int.TryParse(values["JALIUM_WORKS_WORKERS"], out var budget) ? Math.Clamp(budget, 1, 4) : 2;
        long Mebibytes(string name, int fallback) =>
            (int.TryParse(values[name], out int amount) ? Math.Clamp(amount, 1, 4096) : fallback) * 1024L * 1024;
        return new ServiceConfiguration(root, worker, concurrency, principals, subjects,
            Mebibytes("JALIUM_WORKS_UPLOAD_STORE_MIB", 768), Mebibytes("JALIUM_WORKS_UPLOAD_TENANT_MIB", 256));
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
        foreach (var entry in entries)
        {
            if (entry is null || entry.TenantId == Guid.Empty || entry.SubjectId == Guid.Empty || entry.TokenSha256 is not { Length: 64 } hex
                || !hex.All(Uri.IsHexDigit) || !digests.Add(hex))
                throw new InvalidOperationException("服务密钥清单包含无效或重复的条目。");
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

    internal ServicePrincipal? Authenticate(HttpRequest request)
    {
        if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var header) ||
            !string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
            || header.Parameter is not { Length: >= 32 and <= 240 } value)
            return null;
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        return _principals.GetValueOrDefault(digest);
    }

    internal bool ContainsSubject(Guid tenant, Guid subject) => _subjects.ContainsKey((tenant, subject));

    internal string? DisplayName(Guid tenant, Guid subject) => _subjects.GetValueOrDefault((tenant, subject));

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record KeyEntry(Guid TenantId, Guid SubjectId, string TokenSha256, string? DisplayName = null);
}
