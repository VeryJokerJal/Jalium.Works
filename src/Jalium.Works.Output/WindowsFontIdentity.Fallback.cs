using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Jalium.Works.Output;

internal readonly record struct WindowsMappedFont(string Path, uint CollectionIndex, string Family, int Weight, int Width, int Style,
    uint Simulations, float Scale);

internal static unsafe partial class WindowsFontIdentity
{
    private static readonly Guid Factory2Id = new("0439fc60-ca44-4994-8dee-3a9af7b732ec");
    private static readonly Guid AnalysisSourceId = new("688e1a58-5094-47c8-adc8-fbcea60ae92b");
    private static readonly Guid UnknownId = new("00000000-0000-0000-c000-000000000046");

    internal static bool TryMapFallback(string family, bool bold, bool italic, string culture, Rune scalar,
        out WindowsMappedFont match)
    {
        match = default;
        if (family.Length is < 1 or > MaximumFamilyLength || culture.Length is < 1 or > 85 ||
            family.Contains('\0') || culture.Contains('\0')) return false;
        nint factory = 0, collection = 0, fallback = 0, numberSubstitution = 0, font = 0, face = 0, fontFamily = 0;
        try
        {
            if (DWriteCreateFactory(0, in Factory2Id, &factory) < 0 || factory == 0) return false;
            var getSystemCollection = (delegate* unmanaged[Stdcall]<nint, nint*, int, int>)Slot(factory, 3);
            var getSystemFallback = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(factory, 26);
            if (getSystemCollection(factory, &collection, 0) < 0 || collection == 0 ||
                getSystemFallback(factory, &fallback) < 0 || fallback == 0) return false;

            var createNumberSubstitution = (delegate* unmanaged[Stdcall]<nint, uint, char*, int, nint*, int>)Slot(factory, 22);
            var mapCharacters = (delegate* unmanaged[Stdcall]<nint, AnalysisSource*, uint, uint, nint, char*, uint, uint,
                uint, uint*, nint*, float*, int>)Slot(fallback, 3);
            char* characters = stackalloc char[2];
            uint length = (uint)scalar.EncodeToUtf16(new Span<char>(characters, 2));
            nint* methods = stackalloc nint[8];
            WriteAnalysisSourceMethods(methods);
            float scale = 0;
            fixed (char* cultureName = culture)
            fixed (char* familyName = family)
            {
                if (createNumberSubstitution(factory, 2, cultureName, 1, &numberSubstitution) < 0 || numberSubstitution == 0) return false;
                // The analysis source and UTF-16 storage live for the full synchronous MapCharacters call.
                var analysis = new AnalysisSource(methods, characters, length, cultureName, numberSubstitution);
                uint mappedLength = 0;
                if (mapCharacters(fallback, &analysis, 0, length, collection, familyName, bold ? 700u : 400u,
                    italic ? 2u : 0u, 5, &mappedLength, &font, &scale) < 0 || mappedLength != length || font == 0) return false;
            }

            var getTypeface = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(font, 13);
            if (getTypeface(font, &face) < 0 || face == 0 || !TryReadLocalFile(face, out var path, out uint index)) return false;
            var getFamily = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(font, 3);
            if (getFamily(font, &fontFamily) < 0 || fontFamily == 0 || !TryReadFamilyName(fontFamily, out var resolvedFamily)) return false;
            var getWeight = (delegate* unmanaged[Stdcall]<nint, int>)Slot(font, 4);
            var getWidth = (delegate* unmanaged[Stdcall]<nint, int>)Slot(font, 5);
            var getStyle = (delegate* unmanaged[Stdcall]<nint, int>)Slot(font, 6);
            var getSimulations = (delegate* unmanaged[Stdcall]<nint, uint>)Slot(face, 6);
            match = new(path, index, resolvedFamily, getWeight(font), getWidth(font), getStyle(font), getSimulations(face), scale);
            return true;
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
        finally
        {
            Release(fontFamily);
            Release(face);
            Release(font);
            Release(numberSubstitution);
            Release(fallback);
            Release(collection);
            Release(factory);
        }
    }

    private static void WriteAnalysisSourceMethods(nint* methods)
    {
        methods[0] = (nint)(delegate* unmanaged[Stdcall]<AnalysisSource*, Guid*, nint*, int>)&QuerySource;
        methods[1] = (nint)(delegate* unmanaged[Stdcall]<AnalysisSource*, uint>)&RetainSource;
        methods[2] = (nint)(delegate* unmanaged[Stdcall]<AnalysisSource*, uint>)&ReleaseSource;
        methods[3] = (nint)(delegate* unmanaged[Stdcall]<AnalysisSource*, uint, char**, uint*, int>)&SourceTextAt;
        methods[4] = (nint)(delegate* unmanaged[Stdcall]<AnalysisSource*, uint, char**, uint*, int>)&SourceTextBefore;
        methods[5] = (nint)(delegate* unmanaged[Stdcall]<AnalysisSource*, int>)&SourceReadingDirection;
        methods[6] = (nint)(delegate* unmanaged[Stdcall]<AnalysisSource*, uint, uint*, char**, int>)&SourceCulture;
        methods[7] = (nint)(delegate* unmanaged[Stdcall]<AnalysisSource*, uint, uint*, nint*, int>)&SourceNumbers;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AnalysisSource(nint* methods, char* text, uint length, char* culture, nint numbers, bool rtl = false)
    {
        internal nint* Methods = methods;
        internal char* Text = text;
        internal uint Length = length;
        internal char* Culture = culture;
        internal nint Numbers = numbers;
        internal int Direction = rtl ? 1 : 0;
        internal int References = 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int QuerySource(AnalysisSource* source, Guid* id, nint* result)
    {
        *result = 0;
        if (*id != UnknownId && *id != AnalysisSourceId) return unchecked((int)0x80004002);
        *result = (nint)source;
        Interlocked.Increment(ref source->References);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint RetainSource(AnalysisSource* source) => (uint)Interlocked.Increment(ref source->References);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint ReleaseSource(AnalysisSource* source) => (uint)Interlocked.Decrement(ref source->References);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SourceTextAt(AnalysisSource* source, uint position, char** text, uint* length)
    {
        *length = Remaining(source, position);
        *text = *length == 0 ? null : source->Text + position;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SourceTextBefore(AnalysisSource* source, uint position, char** text, uint* length)
    {
        *length = position <= source->Length ? position : 0;
        *text = *length == 0 ? null : source->Text;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SourceReadingDirection(AnalysisSource* source) => source->Direction;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SourceCulture(AnalysisSource* source, uint position, uint* length, char** culture)
    {
        *length = Remaining(source, position);
        *culture = source->Culture;
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SourceNumbers(AnalysisSource* source, uint position, uint* length, nint* numbers)
    {
        *length = Remaining(source, position);
        *numbers = source->Numbers;
        if (*numbers != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(*numbers, 1))(*numbers);
        return 0;
    }

    private static uint Remaining(AnalysisSource* source, uint position) => position < source->Length ? source->Length - position : 0;
}
