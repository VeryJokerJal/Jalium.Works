using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Jalium.Works.Mail;

internal static class MailSievePublisher
{
    private static string ScriptName(Guid accountId) => $"JaliumWorks-{accountId:N}";
    internal static bool Owns(Guid accountId, string name) => name == ScriptName(accountId);

    internal static async Task<MailRuleDeployment> PublishAsync(MailAccount account, MailServerRulePlan plan,
        MailRuleDeployment? previous, string credential, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        var ct = timeout.Token;
        try
        {
            using var client = new TcpClient();
            string host = account.Incoming.Host;
            await client.ConnectAsync(host, 4190, ct).ConfigureAwait(false);
            using var stream = client.GetStream();
            await StartTlsAsync(new MailSieveProtocol(stream, ct)).ConfigureAwait(false);
            using var tls = new SslStream(stream);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.Online
            }, ct).ConfigureAwait(false);
            var secure = new MailSieveProtocol(tls, ct);
            await LoginAsync(secure, account, credential).ConfigureAwait(false);
            var result = await DeployAsync(secure, plan, previous).ConfigureAwait(false);
            try { await secure.CommandAsync("LOGOUT", "退出").ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException) { }
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("连接规则服务器超时，请核查服务器当前脚本后重试。"); }
        catch (AuthenticationException) { throw new InvalidOperationException("无法验证规则服务器的 TLS 证书或安全连接。"); }
        catch (Exception error) when (error is IOException or SocketException)
        { throw new IOException("规则服务器连接中断。请核对 IMAP 同主机的 ManageSieve 4190 端口和当前启用的脚本。"); }
    }

    internal static async Task StartTlsAsync(MailSieveProtocol plain)
    {
        var greeting = await plain.ReadAsync("连接").ConfigureAwait(false);
        if (!greeting.Any(row => row is [var name] && name.Equals("STARTTLS", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("规则服务器未提供 STARTTLS，已停止连接。");
        await plain.CommandAsync("STARTTLS", "升级安全连接").ConfigureAwait(false);
    }

    internal static async Task LoginAsync(MailSieveProtocol secure, MailAccount account, string credential)
    {
        // Only capabilities received after the TLS handshake are trusted for authentication.
        var greeting = await secure.ReadAsync("协商").ConfigureAwait(false);
        string mechanism = account.Authentication == MailAuthentication.Password ? "PLAIN" : "XOAUTH2";
        if (!Capabilities(greeting, "SASL").Contains(mechanism))
            throw new InvalidOperationException($"规则服务器不支持此账户所需的 {mechanism} 认证。");
        string response = account.Authentication == MailAuthentication.Password
            ? "\0" + account.UserName + "\0" + credential
            : "user=" + account.UserName + "\u0001auth=Bearer " + credential + "\u0001\u0001";
        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(response));
        await secure.CommandAsync($"AUTHENTICATE \"{mechanism}\" \"{encoded}\"", "登录").ConfigureAwait(false);
    }

    internal static async Task<MailRuleDeployment> DeployAsync(MailSieveProtocol protocol, MailServerRulePlan plan,
        MailRuleDeployment? previous)
    {
        string name = ScriptName(plan.AccountId);
        string quoted = MailSieve.Quote(name);
        var caps = Capabilities(await protocol.CommandAsync("CAPABILITY", "读取服务器能力").ConfigureAwait(false), "SIEVE");
        var missing = plan.RequiredCapabilities.Where(feature => !caps.Contains(feature)).ToArray();
        if (missing.Length != 0) throw new InvalidOperationException("规则服务器缺少扩展 " + string.Join("、", missing));
        var before = await InspectAsync().ConfigureAwait(false);
        if (before.Active is not null && before.Active != name)
            throw new InvalidOperationException("邮箱正在使用其他活动脚本。请先在服务器上确认现有规则，Works 不会替换它。");
        if (before.Digest is { } found && found != plan.Digest && found != previous?.Digest)
            throw new InvalidOperationException("同名规则已被外部修改或没有本地发布记录，已停止覆盖。");
        if (plan.Deactivate)
        {
            if (before.Active == name)
            {
                if (previous?.ActiveScript != name || previous.Digest != before.Digest) throw Changed();
                await protocol.CommandAsync("SETACTIVE \"\"", "停用规则").ConfigureAwait(false);
            }
        }
        else
        {
            if (before.Digest != plan.Digest)
            {
                await protocol.CommandAsync("CHECKSCRIPT", "检查规则语法", plan.Script).ConfigureAwait(false);
                if (before != await InspectAsync().ConfigureAwait(false)) throw Changed();
                await protocol.CommandAsync("PUTSCRIPT " + quoted, "保存服务器规则", plan.Script).ConfigureAwait(false);
            }
            if (before.Active is null)
            {
                var uploaded = await InspectAsync().ConfigureAwait(false);
                if (uploaded.Active is not null || uploaded.Digest != plan.Digest) throw Changed();
                await protocol.CommandAsync("SETACTIVE " + quoted, "启用规则").ConfigureAwait(false);
            }
        }
        var after = await InspectAsync().ConfigureAwait(false);
        if (after.Active != (plan.Deactivate ? null : name) || after.Digest != (plan.Deactivate ? before.Digest : plan.Digest))
            throw Changed();
        return new(plan.AccountId, after.Active, after.Digest ?? plan.Digest, DateTimeOffset.UtcNow);

        static InvalidOperationException Changed() => new("服务器脚本状态发生变化，请在邮箱服务中核对当前生效的版本。");

        async Task<(string? Active, string? Digest)> InspectAsync()
        {
            var list = await protocol.CommandAsync("LISTSCRIPTS", "读取脚本清单").ConfigureAwait(false);
            string? active = null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in list)
            {
                if (row.Length is < 1 or > 2 || row[0].Length == 0 || !names.Add(row[0])) throw MailSieveProtocol.InvalidReply();
                if (row.Length == 2)
                {
                    if (!row[1].Equals("ACTIVE", StringComparison.OrdinalIgnoreCase) || active is not null)
                        throw MailSieveProtocol.InvalidReply();
                    active = row[0];
                }
            }
            if (!names.Contains(name)) return (active, null);
            var script = await protocol.CommandAsync("GETSCRIPT " + quoted, "读回服务器规则").ConfigureAwait(false);
            if (script is not [[var content]]) throw MailSieveProtocol.InvalidReply();
            return (active, MailMime.Identity(Encoding.UTF8.GetBytes(content)));
        }
    }

    private static HashSet<string> Capabilities(IEnumerable<string[]> greeting, string key) =>
        greeting.Where(row => row is [_, _] && row[0].Equals(key, StringComparison.OrdinalIgnoreCase))
            .SelectMany(row => row[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToHashSet(StringComparer.OrdinalIgnoreCase);
}

public sealed partial class MailWorkspaceSession
{
    /// <summary>Publishes only the reviewed revision on this account's IMAP host via ManageSieve STARTTLS, port 4190.</summary>
    public async Task<MailRuleDeployment> PublishServerRulesAsync(MailServerRulePlan preview, string credential,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ValidateCredential(credential);
        await using var sync = await AcquireSyncAsync(preview.AccountId, cancellationToken).ConfigureAwait(false);
        await using var rules = await AcquireRuleBookAsync(cancellationToken).ConfigureAwait(false);
        MailAccount account;
        MailServerRulePlan plan;
        MailRuleDeployment? previous;
        await using (var handle = await AcquireAsync(cancellationToken).ConfigureAwait(false))
        {
            var state = await ReadAsync(cancellationToken).ConfigureAwait(false);
            CheckRevision(preview.Revision, state.RuleRevision);
            account = FindAccount(state, preview.AccountId);
            plan = MailSieve.Compile(account, state.Rules, state.RuleRevision);
            if (preview.Script != plan.Script || preview.Digest != plan.Digest || preview.EnabledRules != plan.EnabledRules ||
                preview.RequiredCapabilities.IsDefault || !preview.RequiredCapabilities.SequenceEqual(plan.RequiredCapabilities))
                throw new InvalidDataException("待发布的规则与当前预览不一致，请重新检查。");
            previous = state.Deployments.FirstOrDefault(item => item.AccountId == account.Id);
        }
        var deployment = await MailSievePublisher.PublishAsync(account, plan, previous, credential, cancellationToken).ConfigureAwait(false);
        // Once activation has been verified, record the receipt even if the UI closes.
        await using var mailbox = await AcquireAsync(CancellationToken.None).ConfigureAwait(false);
        var current = await ReadAsync(CancellationToken.None).ConfigureAwait(false);
        await WriteAsync(current with
        {
            Revision = Next(current.Revision),
            Deployments = current.Deployments.RemoveAll(item => item.AccountId == account.Id).Add(deployment)
        }, CancellationToken.None).ConfigureAwait(false);
        return deployment;
    }

    private Task<FileStream> AcquireRuleBookAsync(CancellationToken token) =>
        MailLocalFiles.AcquireAsync(Path.Combine(StoragePath, "rules.lock"), token);
}
