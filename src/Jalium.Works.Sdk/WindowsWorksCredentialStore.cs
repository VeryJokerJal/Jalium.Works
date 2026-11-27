using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Jalium.Works.Sdk;

internal sealed unsafe partial class WindowsWorksCredentialStore : IWorksServiceCredentialStore
{
    private const uint GenericCredential = 1;
    private const uint PersistOnComputer = 2;
    private const int MissingCredential = 1168;
    private const int MaximumTokenLength = 240;

    internal static WindowsWorksCredentialStore Instance { get; } = new();

    private WindowsWorksCredentialStore() { }

    public ValueTask<string?> ReadAsync(string target, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CredRead(target, GenericCredential, 0, out var credential))
        {
            int error = Marshal.GetLastPInvokeError();
            return error == MissingCredential ? ValueTask.FromResult<string?>(null) : throw new Win32Exception(error);
        }

        try
        {
            uint size = credential->BlobSize;
            if (credential->Blob == null || size > MaximumTokenLength || size == 0)
                throw new InvalidDataException("Stored Works credential has an invalid size.");
            return ValueTask.FromResult<string?>(System.Text.Encoding.ASCII.GetString(new ReadOnlySpan<byte>(credential->Blob, (int)size)));
        }
        finally
        {
            if (credential->Blob != null && credential->BlobSize <= MaximumTokenLength)
                CryptographicOperations.ZeroMemory(new Span<byte>(credential->Blob, (int)credential->BlobSize));
            CredFree(credential);
        }
    }

    public ValueTask WriteAsync(string target, string bearerToken, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Span<byte> token = stackalloc byte[bearerToken.Length];
        System.Text.Encoding.ASCII.GetBytes(bearerToken, token);
        try
        {
            fixed (char* targetName = target)
            fixed (byte* blob = token)
            {
                var credential = new Credential
                {
                    Type = GenericCredential,
                    TargetName = targetName,
                    Persist = PersistOnComputer,
                    Blob = blob,
                    BlobSize = (uint)token.Length
                };
                if (!CredWrite(&credential, 0))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            return ValueTask.CompletedTask;
        }
        finally { CryptographicOperations.ZeroMemory(token); }
    }

    public ValueTask DeleteAsync(string target, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CredDelete(target, GenericCredential, 0))
        {
            int error = Marshal.GetLastPInvokeError();
            if (error != MissingCredential) throw new Win32Exception(error);
        }
        return ValueTask.CompletedTask;
    }

    // CREDENTIALW contains FILETIME as two DWORDs rather than an aligned 64-bit field.
    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        internal uint Flags;
        internal uint Type;
        internal char* TargetName;
        internal char* Comment;
        internal uint LastWrittenLow;
        internal uint LastWrittenHigh;
        internal uint BlobSize;
        internal byte* Blob;
        internal uint Persist;
        internal uint AttributeCount;
        internal nint Attributes;
        internal char* TargetAlias;
        internal char* UserName;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredRead(string target, uint type, uint flags, out Credential* credential);

    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWrite(Credential* credential, uint flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDelete(string target, uint type, uint flags);

    [LibraryImport("advapi32.dll")]
    private static partial void CredFree(Credential* credential);
}
