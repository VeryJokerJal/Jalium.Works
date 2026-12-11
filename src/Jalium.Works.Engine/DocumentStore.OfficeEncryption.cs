namespace Jalium.Works.Engine;

public static partial class DocumentStore
{
    public static bool SupportsPasswordProtection(DocumentFormat format) =>
        format.IsWordPackage() || format.IsWorkbookPackage() || format == DocumentFormat.Xlsb || format.IsPresentationPackage();

    internal static CompatibilityNotice PasswordProtectionLoss { get; } = new(
        "OFFICE-ENCRYPTION-REMOVED", "打开密码", CompatibilityImpact.PotentialLoss, "输出将生成可直接读取的明文文件。");

    private static SavePreview PreviewPasswordProtection(SavePreview preview, OfficePackageEncryption? protection) =>
        protection is null || SupportsPasswordProtection(preview.Format)
            ? preview : preview with { Notices = preview.Notices.Add(PasswordProtectionLoss) };

    private static void CheckPasswordProtectionFormat(DocumentFormat format, bool passwordRequested)
    {
        if (passwordRequested && !SupportsPasswordProtection(format))
            throw new NotSupportedException("请选择支持打开密码的 Office Open XML 格式。");
    }

    private static Task<OfficePackageEncryption?> PrepareProtectionAsync(OfficePackageEncryption? current,
        DocumentFormat format, string? password, CancellationToken token) =>
        password is null ? Task.FromResult(SupportsPasswordProtection(format) ? current : null)
            : Task.Run<OfficePackageEncryption?>(() => OfficePackageEncryption.Create(password, token), token);
}
