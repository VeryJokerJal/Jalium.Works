using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Jalium.Works.Output;

internal static partial class NativePdfSaslPrep
{
    private const int MaximumInput = 1024;

    private static class Normalizer
    {
        internal static readonly bool Available = "\u2168".Normalize(NormalizationForm.FormKC) == "IX";
    }

    internal static bool TryEncode(ReadOnlySpan<char> password, bool allowUnicode, Span<byte> bytes, out int length)
    {
        length = 0;
        if (password.Length > MaximumInput) return false;
        if (!password.ContainsAnyExceptInRange(' ', '~'))
        {
            length = Math.Min(password.Length, bytes.Length);
            for (int i = 0; i < length; i++) bytes[i] = (byte)password[i];
            return true;
        }
        if (!allowUnicode || !Normalizer.Available) return false;

        Span<char> mapped = stackalloc char[password.Length];
        try
        {
            int used = 0;
            while (!password.IsEmpty)
            {
                if (Rune.DecodeFromUtf16(password, out var rune, out int consumed) != OperationStatus.Done) return false;
                password = password[consumed..];
                int value = rune.Value;
                // The established PDF mapping gives non-ASCII spaces precedence over deletion for U+200B.
                if (InRanges(NonAsciiSpaces, value)) mapped[used++] = ' ';
                else if (!InRanges(MappedToNothing, value))
                {
                    // Leave characters with version-dependent normalization to the compatibility reader.
                    if (InRanges(Unassigned, value) || value is 0x2f868 or 0x2f874 or 0x2f91f or 0x2f95f or 0x2f9bf)
                        return false;
                    used += rune.EncodeToUtf16(mapped[used..]);
                }
            }

            if (used == 0) return true;
            var normalized = new string(mapped[..used]).Normalize(NormalizationForm.FormKC);
            if (!ValidatePrepared(normalized)) return false;

            Span<byte> encoded = stackalloc byte[4];
            try
            {
                foreach (var rune in normalized.EnumerateRunes())
                {
                    if (length == bytes.Length) break;
                    int encodedLength = rune.EncodeToUtf8(encoded);
                    int copied = Math.Min(encodedLength, bytes.Length - length);
                    encoded[..copied].CopyTo(bytes[length..]);
                    length += copied;
                }
            }
            finally { CryptographicOperations.ZeroMemory(encoded); }
            return true;
        }
        catch (ArgumentException) { return false; }
        finally { CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(mapped)); }
    }

    private static bool ValidatePrepared(string normalized)
    {
        bool hasRightToLeft = false, hasLeftToRight = false;
        bool firstIsRightToLeft = false, lastIsRightToLeft = false;
        int offset = 0;
        foreach (var rune in normalized.EnumerateRunes())
        {
            int value = rune.Value;
            if (InRanges(Prohibited, value) || InRanges(Unassigned, value)) return false;
            lastIsRightToLeft = InRanges(RightToLeft, value);
            if (offset++ == 0) firstIsRightToLeft = lastIsRightToLeft;
            hasRightToLeft |= lastIsRightToLeft;
            hasLeftToRight |= InRanges(LeftToRight, value);
        }
        return !hasRightToLeft || !hasLeftToRight && firstIsRightToLeft && lastIsRightToLeft;
    }

    private static bool InRanges(ReadOnlySpan<int> pairs, int value)
    {
        int low = 0, high = pairs.Length / 2;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (value < pairs[2 * middle]) high = middle;
            else if (value > pairs[2 * middle + 1]) low = middle + 1;
            else return true;
        }
        return false;
    }
}
