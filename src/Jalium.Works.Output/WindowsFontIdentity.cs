using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Jalium.Works.Output;

/// <summary>Verifies that Windows resolves a family and style to the catalog's exact local font face.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsFontIdentity
{
    private const int MaximumFamilyLength = 128, MaximumPathLength = 32_767;
    private static readonly Guid FactoryId = new("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
    private static readonly Guid LocalLoaderId = new("b2d9f3ec-c9fe-4a11-a2ec-d86208f7c0a2");

    [DllImport("dwrite.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DWriteCreateFactory(uint type, in Guid interfaceId, nint* factory);

    internal static bool Matches(string familyName, bool bold, bool italic, InstalledOpenTypeFont candidate,
        [NotNullWhen(true)] out string? resolvedFamily)
    {
        resolvedFamily = null;
        if (familyName.Length is < 1 or > MaximumFamilyLength || familyName.Contains('\0')) return false;
        nint factory = 0, collection = 0, family = 0, font = 0, face = 0;
        try
        {
            if (DWriteCreateFactory(0, in FactoryId, &factory) < 0 || factory == 0) return false;
            var getSystemCollection = (delegate* unmanaged[Stdcall]<nint, nint*, int, int>)Slot(factory, 3);
            if (getSystemCollection(factory, &collection, 0) < 0 || collection == 0) return false;

            uint familyIndex = 0;
            int exists = 0;
            var findFamily = (delegate* unmanaged[Stdcall]<nint, char*, uint*, int*, int>)Slot(collection, 5);
            fixed (char* name = familyName)
                if (findFamily(collection, name, &familyIndex, &exists) < 0 || exists == 0) return false;

            var getFamily = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(collection, 4);
            if (getFamily(collection, familyIndex, &family) < 0 || family == 0) return false;
            var matchFont = (delegate* unmanaged[Stdcall]<nint, uint, uint, uint, nint*, int>)Slot(family, 7);
            if (matchFont(family, bold ? 700u : 400u, 5, italic ? 2u : 0u, &font) < 0 || font == 0) return false;

            var getTypeface = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(font, 13);
            if (getTypeface(font, &face) < 0 || face == 0) return false;
            var getSimulations = (delegate* unmanaged[Stdcall]<nint, uint>)Slot(face, 6);
            return getSimulations(face) == 0 && TryReadLocalFile(face, out var path, out uint index) &&
                candidate.MatchesWindowsFace(path, index) && TryReadFamilyName(family, out resolvedFamily);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
        finally
        {
            Release(face);
            Release(font);
            Release(family);
            Release(collection);
            Release(factory);
        }
    }

    private static bool TryReadFamilyName(nint family, [NotNullWhen(true)] out string? name)
    {
        name = null;
        nint localized = 0;
        try
        {
            var getNames = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(family, 6);
            if (getNames(family, &localized) < 0 || localized == 0) return false;
            uint length = 0;
            var getLength = (delegate* unmanaged[Stdcall]<nint, uint, uint*, int>)Slot(localized, 7);
            if (getLength(localized, 0, &length) < 0 || length is 0 or > MaximumFamilyLength) return false;
            char* buffer = stackalloc char[(int)length + 1];
            var getString = (delegate* unmanaged[Stdcall]<nint, uint, char*, uint, int>)Slot(localized, 8);
            if (getString(localized, 0, buffer, length + 1) < 0) return false;
            name = new(buffer, 0, (int)length);
            return true;
        }
        finally { Release(localized); }
    }

    private static bool TryReadLocalFile(nint face, [NotNullWhen(true)] out string? sourcePath, out uint index)
    {
        sourcePath = null;
        index = 0;
        nint file = 0, loader = 0, localLoader = 0;
        try
        {
            uint count = 0;
            var getFiles = (delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)Slot(face, 4);
            if (getFiles(face, &count, null) < 0 || count != 1 ||
                getFiles(face, &count, &file) < 0 || count != 1 || file == 0) return false;

            var getLoader = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(file, 4);
            if (getLoader(file, &loader) < 0 || loader == 0) return false;
            Guid localLoaderId = LocalLoaderId;
            var queryInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(loader, 0);
            if (queryInterface(loader, &localLoaderId, &localLoader) < 0 || localLoader == 0) return false;

            nint key = 0;
            uint keySize = 0, pathLength = 0;
            var getKey = (delegate* unmanaged[Stdcall]<nint, nint*, uint*, int>)Slot(file, 3);
            var getPathLength = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint*, int>)Slot(localLoader, 4);
            if (getKey(file, &key, &keySize) < 0 || key == 0 || keySize == 0 ||
                getPathLength(localLoader, key, keySize, &pathLength) < 0 || pathLength is 0 or > MaximumPathLength) return false;

            Span<char> path = pathLength < 512 ? stackalloc char[(int)pathLength + 1] : new char[(int)pathLength + 1];
            var getPath = (delegate* unmanaged[Stdcall]<nint, nint, uint, char*, uint, int>)Slot(localLoader, 5);
            fixed (char* value = path)
                if (getPath(localLoader, key, keySize, value, (uint)path.Length) < 0) return false;
            var getFaceIndex = (delegate* unmanaged[Stdcall]<nint, uint>)Slot(face, 5);
            sourcePath = new(path[..(int)pathLength]);
            index = getFaceIndex(face);
            return true;
        }
        finally
        {
            Release(localLoader);
            Release(loader);
            Release(file);
        }
    }

    // Slot numbers follow the interfaces and base interfaces defined in dwrite.h.
    private static nint Slot(nint instance, int index) => (*(nint**)instance)[index];

    private static void Release(nint instance)
    {
        if (instance != 0)
            ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(instance, 2))(instance);
    }
}
