using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Jalium.Works.Output;
using PdfSharp.Pdf.IO;
using ModelPdf = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Pdf;

public enum PdfEncryptionAlgorithm { Aes128, Aes256 }
public enum PdfPrintPermission { None, LowResolution, FullQuality }

/// <summary>Permissions assigned to the PDF's user credential when creating a protected copy.</summary>
public sealed record PdfProtectionOptions(PdfEncryptionAlgorithm Algorithm = PdfEncryptionAlgorithm.Aes256,
    PdfPrintPermission Print = PdfPrintPermission.None, bool AllowExtraction = false, bool AllowAnnotations = false,
    bool AllowFormFilling = false, bool AllowModification = false, bool AllowPageAssembly = false);

internal static class PdfProtection
{
    internal static Task<ModelPdf> WriteAsync(ModelPdf source, ReadOnlyMemory<char> userPassword,
        ReadOnlyMemory<char> ownerPassword, PdfProtectionOptions options, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(options.Algorithm) || !Enum.IsDefined(options.Print))
            throw new ArgumentException("PDF 加密算法或打印权限无效。", nameof(options));
        if (ownerPassword.IsEmpty || ownerPassword.Span.SequenceEqual(userPassword.Span))
            throw new ArgumentException("所有者口令必须非空，并与查看口令不同。", nameof(ownerPassword));
        CheckPassword(userPassword.Span, options.Algorithm);
        CheckPassword(ownerPassword.Span, options.Algorithm);
        token.ThrowIfCancellationRequested();
        char[] user = userPassword.ToArray(), owner = ownerPassword.ToArray();
        return Task.Run(() =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (!source.Bytes.IsDefaultOrEmpty && NativePdfStructure.TryWriteProtectedCopy(source.Bytes.AsMemory(), user,
                        owner, options.Algorithm == PdfEncryptionAlgorithm.Aes256, PermissionFlags(options), token, out var bytes))
                    return new ModelPdf(Guid.NewGuid(), ImmutableCollectionsMarshal.AsImmutableArray(bytes));
                return WriteWithCompatibilityReader(source, user, owner, options, token);
            }
            finally
            {
                Array.Clear(user);
                Array.Clear(owner);
            }
        });
    }

    private static int PermissionFlags(PdfProtectionOptions options)
    {
        // Reserved high bits and accessibility bit follow the Standard Security permission mask.
        int flags = unchecked((int)0xfffff2c0);
        if (options.Print != PdfPrintPermission.None) flags |= 1 << 2;
        if (options.AllowModification) flags |= 1 << 3;
        if (options.AllowExtraction) flags |= 1 << 4;
        if (options.AllowAnnotations) flags |= 1 << 5;
        if (options.AllowFormFilling) flags |= 1 << 8;
        if (options.AllowPageAssembly) flags |= 1 << 10;
        if (options.Print == PdfPrintPermission.FullQuality) flags |= 1 << 11;
        return flags;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ModelPdf WriteWithCompatibilityReader(ModelPdf source, char[] user, char[] owner, PdfProtectionOptions options,
        CancellationToken token)
    {
        using var input = PdfEditableFile.Input(source);
        using var file = PdfEditableFile.Open(input, PdfDocumentOpenMode.Modify);
        if (PdfEditableFile.ContainsSignatures(file, token))
            throw new NotSupportedException("带签名或认证权限的 PDF 无法重写为加密副本。");
        var settings = file.SecuritySettings;
        var handler = file.SecurityHandler;
        if (options.Algorithm == PdfEncryptionAlgorithm.Aes256)
        {
            file.Version = Math.Max(file.Version, 20);
            handler.SetEncryptionToV5();
        }
        else
        {
            file.Version = Math.Max(file.Version, 16);
            handler.SetEncryptionToV4UsingAES();
        }
        var viewer = new string(user);
        settings.UserPassword = viewer;
        settings.OwnerPassword = new string(owner);
        settings.PermitPrint = options.Print != PdfPrintPermission.None;
        settings.PermitFullQualityPrint = options.Print == PdfPrintPermission.FullQuality;
        settings.PermitExtractContent = options.AllowExtraction;
        settings.PermitAnnotations = options.AllowAnnotations;
        settings.PermitFormsFill = options.AllowFormFilling;
        settings.PermitModifyDocument = options.AllowModification;
        settings.PermitAssembleDocument = options.AllowPageAssembly;
        var protectedCopy = PdfEditableFile.SaveCopy(file, token);
        // Confirm the prepared viewer and empty credentials cannot authenticate as owner after SASLprep.
        if (options.Algorithm == PdfEncryptionAlgorithm.Aes256 &&
            (PdfReadAccess.CanOpenAsOwner(protectedCopy.Bytes, viewer) ||
                (viewer.Length > 0 && PdfReadAccess.CanOpenAsOwner(protectedCopy.Bytes, ""))))
            throw new ArgumentException("所有者口令经过 PDF 规范化后必须非空，并与查看口令不同。", "ownerPassword");
        return protectedCopy;
    }

    private static void CheckPassword(ReadOnlySpan<char> password, PdfEncryptionAlgorithm algorithm)
    {
        // Legacy Standard Security transforms the password to PDFDocEncoding. The writer accepts
        // printable ASCII for that mode so the owner and viewing credentials cannot collide after conversion.
        if (algorithm == PdfEncryptionAlgorithm.Aes128)
        {
            if (password.Length > 32 || password.ContainsAnyExceptInRange(' ', '~'))
                throw new ArgumentException("AES-128 的新口令须为不超过 32 字符的可打印 ASCII。");
            return;
        }
        if (Encoding.UTF8.GetByteCount(password) > 127)
            throw new ArgumentException("AES-256 的新口令以 UTF-8 编码后不得超过 127 字节。");
    }
}
