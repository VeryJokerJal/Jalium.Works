using System.Runtime.InteropServices;

namespace Jalium.Works.Output;

/// <summary>Paragraph and line reordering backed by the platform’s ICU implementation of Unicode UAX #9.</summary>
internal sealed class UnicodeBidi : IDisposable
{
    private static readonly Lazy<Api?> Platform = new(Api.Load);
    private readonly Api _api;
    private GCHandle _source;
    private nint _paragraph;
    private nint _line;

    internal readonly record struct VisualRun(int Start, int Length, bool RightToLeft);

    private UnicodeBidi(Api api, string text)
    {
        _api = api;
        _source = GCHandle.Alloc(text, GCHandleType.Pinned);
        _paragraph = api.Open();
        _line = api.Open();
        if (_paragraph == 0 || _line == 0) return;
        int error = 0;
        const byte automaticLeftDefault = 0xFE;
        api.SetParagraph(_paragraph, _source.AddrOfPinnedObject(), text.Length, automaticLeftDefault, 0, ref error);
        if (error > 0) return;
        var data = api.GetLevels(_paragraph, ref error);
        if (error > 0 || data == 0) return;
        Levels = new byte[text.Length];
        Marshal.Copy(data, Levels, 0, Levels.Length);
    }

    internal static bool IsAvailable => Platform.Value is not null;
    internal byte[]? Levels { get; }

    internal static UnicodeBidi? Open(string text)
    {
        if (text.Length == 0 || Platform.Value is not { } api) return null;
        var bidi = new UnicodeBidi(api, text);
        if (bidi.Levels is not null) return bidi;
        bidi.Dispose();
        return null;
    }

    internal VisualRun[] LineRuns(int start, int end)
    {
        int error = 0;
        _api.SetLine(_paragraph, start, end, _line, ref error);
        int count = error <= 0 ? _api.CountRuns(_line, ref error) : 0;
        if (error > 0 || count <= 0) return [new(start, end - start, false)];
        var runs = new VisualRun[count];
        for (int index = 0; index < count; index++)
        {
            int direction = _api.GetRun(_line, index, out int offset, out int length);
            runs[index] = new(start + offset, length, direction == 1);
        }
        return runs;
    }

    public void Dispose()
    {
        if (_line != 0) _api.Close(_line);
        if (_paragraph != 0) _api.Close(_paragraph);
        _line = _paragraph = 0;
        if (_source.IsAllocated) _source.Free();
    }

    private sealed class Api(nint library, string suffix)
    {
        internal readonly OpenBidi Open = Function<OpenBidi>(library, "ubidi_open" + suffix);
        internal readonly CloseBidi Close = Function<CloseBidi>(library, "ubidi_close" + suffix);
        internal readonly SetParagraphText SetParagraph = Function<SetParagraphText>(library, "ubidi_setPara" + suffix);
        internal readonly ResolvedLevels GetLevels = Function<ResolvedLevels>(library, "ubidi_getLevels" + suffix);
        internal readonly SetVisualLine SetLine = Function<SetVisualLine>(library, "ubidi_setLine" + suffix);
        internal readonly CountVisualRuns CountRuns = Function<CountVisualRuns>(library, "ubidi_countRuns" + suffix);
        internal readonly GetVisualRun GetRun = Function<GetVisualRun>(library, "ubidi_getVisualRun" + suffix);

        private static T Function<T>(nint library, string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

        internal static Api? Load()
        {
            if (OperatingSystem.IsWindows())
                return Try(Path.Combine(Environment.SystemDirectory, "icu.dll"), null) ??
                    Try(Path.Combine(Environment.SystemDirectory, "icuuc.dll"), null);
            if (OperatingSystem.IsMacOS()) return Try("/usr/lib/libicucore.A.dylib", null);
            if (!OperatingSystem.IsLinux()) return null;
            if (Try("libicuuc.so", null) is { } unversioned) return unversioned;
            for (int version = 99; version >= 60; version--)
                if (Try($"libicuuc.so.{version}", version) is { } installed) return installed;
            return null;
        }

        private static Api? Try(string name, int? version)
        {
            if (!NativeLibrary.TryLoad(name, out nint library)) return null;
            string? suffix = NativeLibrary.TryGetExport(library, "ubidi_open", out _) ? "" : null;
            if (suffix is null && version is { } pinned && NativeLibrary.TryGetExport(library, $"ubidi_open_{pinned}", out _))
                suffix = $"_{pinned}";
            if (suffix is null && version is null)
            {
                for (int candidate = 99; candidate >= 60; candidate--)
                {
                    if (!NativeLibrary.TryGetExport(library, $"ubidi_open_{candidate}", out _)) continue;
                    suffix = $"_{candidate}";
                    break;
                }
            }
            if (suffix is not null)
            {
                try { return new Api(library, suffix); }
                catch (EntryPointNotFoundException) { }
            }
            NativeLibrary.Free(library);
            return null;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint OpenBidi();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void CloseBidi(nint text);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetParagraphText(nint paragraph, nint utf16, int length, byte direction, nint levels, ref int error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint ResolvedLevels(nint paragraph, ref int error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetVisualLine(nint paragraph, int left, int right, nint line, ref int error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CountVisualRuns(nint line, ref int error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetVisualRun(nint line, int index, out int start, out int length);
}
