using Jalium.Works.Sdk;

namespace Jalium.Works.Server;

internal static class SessionRoutes
{
    private sealed class LoginEndpoint { }
    private static readonly object DeviceKey = new();
    internal static Guid? Device(HttpContext context) => context.Items[DeviceKey] as Guid?;
    internal static void SetDevice(HttpContext context, Guid id) => context.Items[DeviceKey] = id;
    internal static bool AcceptsSignIn(HttpContext context) => context.GetEndpoint()?.Metadata.GetMetadata<LoginEndpoint>() is not null;

    internal static void Map(WebApplication app, ServiceConfiguration configuration, Func<HttpContext, ServicePrincipal> principal)
    {
        const string path = "/v1/sessions";
        var devices = configuration.Devices;
        app.MapPost(path, async (HttpContext context, CancellationToken token) =>
        {
            if (Device(context).HasValue)
                throw ConversionQueue.Failure(403, "SIGN_IN_REQUIRED", "设备会话不能创建其他会话。", "请重新登录。");
            var login = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.DeviceLogin, token, 1024);
            return devices.Issue(principal(context), login.DeviceName);
        }).WithAudit(RemoteServiceOperation.SignIn).RequireRateLimiting("device-login");

        app.MapGet(path, (HttpContext context) => devices.List(principal(context), Device(context)))
            .WithAudit(RemoteServiceOperation.ReadDevices);

        app.MapDelete(path + "/{id:guid}", (HttpContext context, Guid id) =>
        {
            devices.Revoke(principal(context), id);
            return TypedResults.NoContent();
        }).WithAudit(RemoteServiceOperation.RevokeDevice);

        app.MapDelete(path + "/others", (HttpContext context) =>
        {
            devices.RevokeOthers(principal(context), Device(context));
            return TypedResults.NoContent();
        }).WithAudit(RemoteServiceOperation.RevokeOtherDevices);

        app.MapPost(path + "/refresh", (HttpContext context, ServiceAuditJournal journal) =>
        {
            var digest = ServiceConfiguration.CredentialDigest(context.Request) ?? throw DeviceSessions.InvalidGrant();
            return RecordAsync(context, journal, RemoteServiceOperation.RefreshDevice, devices.Refresh(digest));
        }).WithMetadata(new LoginEndpoint()).RequireRateLimiting("device-login");

        app.MapGet(path + "/organization", () => Identity().Login)
            .WithMetadata(new LoginEndpoint()).RequireRateLimiting("device-login");

        app.MapPost(path + "/organization", async (HttpContext context, ServiceAuditJournal journal, CancellationToken token) =>
        {
            var request = await DocumentRoutes.ReadJson(context, WorksProtocolJson.Default.OrganizationCode, token, 8192);
            var identity = await Identity().ExchangeAsync(request, token);
            var grant = devices.Issue(identity.Owner, request.DeviceName, identity.ExpiresAt, identity.Mfa);
            return await RecordAsync(context, journal, RemoteServiceOperation.SignIn, grant);
        }).WithMetadata(new LoginEndpoint()).RequireRateLimiting("device-login");

        OrganizationIdentity Identity() => configuration.Identity ?? throw ConversionQueue.Failure(404,
            "SSO_UNAVAILABLE", "此服务未启用组织登录。", "请使用服务令牌或联系组织管理员。");

        // The subject only becomes known after the external code or refresh grant has been verified.
        async Task<DeviceGrant> RecordAsync(HttpContext context, ServiceAuditJournal journal,
            RemoteServiceOperation operation, DeviceGrant grant)
        {
            var subject = new ServicePrincipal(grant.TenantId, grant.SubjectId);
            var scope = new ServiceAuditScope(subject, operation, grant.Device.Id, null);
            try
            {
                await scope.StartAsync(context, journal);
                await scope.CompleteAsync(journal, 200, null, false);
                return grant;
            }
            catch
            {
                devices.Revoke(subject, grant.Device.Id);
                throw;
            }
        }
    }
}
