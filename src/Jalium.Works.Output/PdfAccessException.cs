namespace Jalium.Works.Output;

public enum PdfAccessError { PasswordRequired, InvalidPassword, PermissionDenied, UnsupportedEncryption }

public sealed class PdfAccessException : InvalidOperationException
{
    public PdfAccessError Error { get; }

    internal PdfAccessException(PdfAccessError error, string message) : base(message) => Error = error;

    internal static PdfAccessException RequiresPassword() => new(PdfAccessError.PasswordRequired, "受保护的 PDF 需要先通过口令授权。");

    internal static PdfAccessException RejectedPassword() => new(PdfAccessError.InvalidPassword, "PDF 口令不正确。");

    internal static PdfAccessException DeniedExtraction() => new(PdfAccessError.PermissionDenied, "当前 PDF 权限禁止提取文本。");

    internal static PdfAccessException Unsupported() => new(PdfAccessError.UnsupportedEncryption, "此 PDF 的加密配置无法读取。");
}
