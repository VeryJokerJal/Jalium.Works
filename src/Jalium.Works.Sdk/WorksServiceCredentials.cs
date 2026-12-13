using System.Security.Cryptography;
using System.Text;

namespace Jalium.Works.Sdk;

/// <summary>Persists Works bearer credentials in a platform credential store or managed secret service.</summary>
public interface IWorksServiceCredentialStore
{
    ValueTask<string?> ReadAsync(string target, CancellationToken cancellationToken = default);
    ValueTask WriteAsync(string target, string bearerToken, CancellationToken cancellationToken = default);
    ValueTask DeleteAsync(string target, CancellationToken cancellationToken = default);
}

/// <summary>Identifies a stored bearer credential for one Works service address and local profile.</summary>
public sealed class WorksServiceCredentials
{
    private readonly IWorksServiceCredentialStore _store;
    private readonly string _target;

    public WorksServiceCredentials(Uri serviceAddress, IWorksServiceCredentialStore store, string profile = "default")
    {
        ArgumentNullException.ThrowIfNull(serviceAddress);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrEmpty(profile);
        if (!IsServiceAddress(serviceAddress) || !serviceAddress.AbsolutePath.EndsWith('/') ||
            serviceAddress.UserInfo.Length != 0 || serviceAddress.Query.Length != 0 || serviceAddress.Fragment.Length != 0)
            throw new ArgumentException("凭据需要不含查询参数、片段或用户信息并以斜杠结尾的服务地址。", nameof(serviceAddress));
        if (profile.Length > 80 || !profile.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-'))
            throw new ArgumentException("凭据配置名称只能使用字母、数字、点、下划线或连字符，长度不得超过 80。", nameof(profile));

        ServiceAddress = serviceAddress;
        _store = store;
        _target = "Jalium.Works/service/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serviceAddress.AbsoluteUri + "\n" + profile)));
    }

    public Uri ServiceAddress { get; }

    internal sealed class DeviceStore(Func<CancellationToken, ValueTask<string?>> read) : IWorksServiceCredentialStore
    {
        public ValueTask<string?> ReadAsync(string target, CancellationToken token) => read(token);
        public ValueTask WriteAsync(string target, string bearerToken, CancellationToken token) =>
            throw new InvalidOperationException("设备令牌由会话管理。");
        public ValueTask DeleteAsync(string target, CancellationToken token) =>
            throw new InvalidOperationException("请注销设备会话。");
    }

    /// <summary>Opens a profile backed by the current user's Windows Credential Manager.</summary>
    public static WorksServiceCredentials OpenWindows(Uri serviceAddress, string profile = "default")
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("当前平台的宿主需要提供系统凭据库或密钥服务。");
        return new WorksServiceCredentials(serviceAddress, WindowsWorksCredentialStore.Instance, profile);
    }

    /// <summary>Creates or replaces the stored bearer token.</summary>
    public async ValueTask SaveAsync(string bearerToken, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bearerToken);
        if (!IsBearer(bearerToken))
            throw new ArgumentException("服务令牌需要 32 至 240 个有效 Bearer 字符。", nameof(bearerToken));
        cancellationToken.ThrowIfCancellationRequested();
        try { await _store.WriteAsync(_target, bearerToken, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw new OperationCanceledException(cancellationToken); }
        catch (Exception error) when (error is not OutOfMemoryException) { throw StorageError(); }
    }

    /// <summary>Removes the credential. A missing entry is treated as already removed.</summary>
    public async ValueTask RemoveAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try { await _store.DeleteAsync(_target, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw new OperationCanceledException(cancellationToken); }
        catch (Exception error) when (error is not OutOfMemoryException) { throw StorageError(); }
    }

    internal void MatchAddress(Uri? address)
    {
        if (address is not { IsAbsoluteUri: true } ||
            !string.Equals(address.AbsoluteUri, ServiceAddress.AbsoluteUri, StringComparison.Ordinal))
            throw new ArgumentException("HTTP 客户端地址与服务凭据不匹配。", nameof(address));
    }

    internal async ValueTask<string> ReadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string? bearer;
        try { bearer = await _store.ReadAsync(_target, token).ConfigureAwait(false); }
        catch (WorksSdkException) when (_store is DeviceStore) { throw; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (Exception error) when (error is not OutOfMemoryException) { throw StorageError(); }
        if (bearer is null || !IsBearer(bearer))
            throw WorksSdk.Error("CREDENTIAL_REQUIRED", "service-auth", "未找到有效的服务令牌。", "在凭据库中设置此服务和配置的令牌。");
        return bearer;
    }

    internal static bool IsServiceAddress(Uri address) => address.IsAbsoluteUri &&
        (address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback));

    private static bool IsBearer(string token)
    {
        if (token.Length is < 32 or > 240)
            return false;
        var data = token.AsSpan().TrimEnd('=');
        if (data.IsEmpty)
            return false;
        foreach (char ch in data)
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '~' or '+' or '/' or '-'))
                return false;
        return true;
    }

    private static WorksSdkException StorageError()
        => WorksSdk.Error("CREDENTIAL_STORE_FAILED", "service-auth", "无法访问服务凭据库。", "检查当前账户对凭据库的访问权限。");
}
