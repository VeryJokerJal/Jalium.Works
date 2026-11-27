using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Jalium.Works.Output;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct WindowsGlyphOrigin(float X, float Y);

internal sealed record WindowsGlyphRun(ushort[] Glyphs, ushort[] Map, float[] Advances, WindowsGlyphOrigin[] Origins);

internal static unsafe partial class WindowsFontIdentity
{
    private static readonly Guid Factory5Id = new("958db99a-be2a-4f09-af7d-65189803d1d3");
    private static readonly Guid AnalysisSinkId = new("5810cd44-0ca0-4701-b3fa-bec5182ae4f6");

    internal sealed partial class TextShaper : IDisposable
    {
        private const int MaximumFaces = 32, MaximumFontBytes = 64 * 1024 * 1024, MaximumTextUnits = 16_384;
        private readonly List<Face> _faces = [];
        private nint _factory, _analyzer, _loader;
        private int _fontBytes;

        private TextShaper(nint factory, nint analyzer, nint loader) => (_factory, _analyzer, _loader) = (factory, analyzer, loader);

        internal static bool TryCreate([NotNullWhen(true)] out TextShaper? shaper)
        {
            shaper = null;
            nint factory = 0, analyzer = 0, loader = 0;
            try
            {
                if (DWriteCreateFactory(0, in Factory5Id, &factory) < 0 || factory == 0) return false;
                var createAnalyzer = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(factory, 21);
                var createLoader = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(factory, 44);
                var registerLoader = (delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(factory, 13);
                if (createAnalyzer(factory, &analyzer) < 0 || analyzer == 0 || createLoader(factory, &loader) < 0 ||
                    loader == 0 || registerLoader(factory, loader) < 0) return false;
                shaper = new(factory, analyzer, loader);
                factory = analyzer = loader = 0;
                return true;
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return false;
            }
            finally
            {
                Release(loader);
                Release(analyzer);
                Release(factory);
            }
        }

        internal bool TryOpenFont(ReadOnlySpan<byte> bytes, int index, [NotNullWhen(true)] out Face? result)
        {
            result = null;
            if (_factory == 0 || bytes.IsEmpty || bytes.Length > MaximumFontBytes - _fontBytes || index < 0 || _faces.Count == MaximumFaces)
                return false;
            nint file = 0, face = 0;
            try
            {
                var reference = (delegate* unmanaged[Stdcall]<nint, nint, byte*, uint, nint, nint*, int>)Slot(_loader, 4);
                fixed (byte* address = bytes)
                    if (reference(_loader, _factory, address, (uint)bytes.Length, 0, &file) < 0 || file == 0) return false;
                int supported = 0, type = 0, faceType = 0;
                uint count = 0;
                var analyze = (delegate* unmanaged[Stdcall]<nint, int*, int*, int*, uint*, int>)Slot(file, 5);
                if (analyze(file, &supported, &type, &faceType, &count) < 0 || supported == 0 || (uint)index >= count) return false;
                var openFace = (delegate* unmanaged[Stdcall]<nint, int, uint, nint*, uint, uint, nint*, int>)Slot(_factory, 9);
                if (openFace(_factory, faceType, 1, &file, (uint)index, 0, &face) < 0 || face == 0) return false;
                result = new(face);
                _faces.Add(result);
                _fontBytes += bytes.Length;
                face = 0;
                return true;
            }
            finally
            {
                Release(face);
                Release(file);
            }
        }

        internal bool TryShape(Face face, ReadOnlySpan<char> text, int scriptAt, bool rtl, float points, string culture,
            [NotNullWhen(true)] out WindowsGlyphRun? result)
        {
            result = null;
            if (_analyzer == 0 || (uint)scriptAt >= (uint)text.Length || text.Length > MaximumTextUnits ||
                !float.IsFinite(points) || points is <= 0 or > 4096) return false;
            const int defaultScriptShape = 0;
            uint length = (uint)text.Length, maximumGlyphs = (uint)(text.Length * 3 + 16), count = 0;
            ushort[] map = new ushort[length], textProperties = new ushort[length];
            ushort[] ids = new ushort[maximumGlyphs], glyphProperties = new ushort[maximumGlyphs];
            fixed (char* input = text)
            fixed (char* locale = culture)
            fixed (ushort* clusterMap = map, charProps = textProperties, glyphIds = ids, glyphProps = glyphProperties)
            {
                if (!TryFindScript(input, length, (uint)scriptAt, rtl, locale, out var script) || script.Shapes != defaultScriptShape) return false;
                var getGlyphs = (delegate* unmanaged[Stdcall]<nint, char*, uint, nint, int, int, ScriptAnalysis*, char*, nint,
                    nint, nint, uint, uint, ushort*, ushort*, ushort*, ushort*, uint*, int>)Slot(_analyzer, 7);
                if (getGlyphs(_analyzer, input, length, face.Pointer, 0, rtl ? 1 : 0, &script, locale, 0, 0, 0, 0,
                    maximumGlyphs, clusterMap, charProps, glyphIds, glyphProps, &count) < 0 || count == 0 || count > maximumGlyphs) return false;

                var advances = new float[count];
                var positions = new GlyphOffset[count];
                var origins = new WindowsGlyphOrigin[count];
                fixed (float* glyphAdvances = advances)
                fixed (GlyphOffset* glyphOffsets = positions)
                fixed (WindowsGlyphOrigin* glyphOrigins = origins)
                {
                    var place = (delegate* unmanaged[Stdcall]<nint, char*, ushort*, ushort*, uint, ushort*, ushort*, uint,
                        nint, float, int, int, ScriptAnalysis*, char*, nint, nint, uint, float*, GlyphOffset*, int>)Slot(_analyzer, 8);
                    if (place(_analyzer, input, clusterMap, charProps, length, glyphIds, glyphProps, count, face.Pointer, points,
                        0, rtl ? 1 : 0, &script, locale, 0, 0, 0, glyphAdvances, glyphOffsets) < 0) return false;
                    var run = new GlyphRun(face.Pointer, points, count, glyphIds, glyphAdvances, glyphOffsets, 0, rtl ? 1u : 0u);
                    var computeOrigins = (delegate* unmanaged[Stdcall]<nint, GlyphRun*, WindowsGlyphOrigin, WindowsGlyphOrigin*, int>)Slot(_factory, 41);
                    if (computeOrigins(_factory, &run, new(rtl ? advances.Sum() : 0, 0), glyphOrigins) < 0) return false;
                }
                result = new(ids[..(int)count], map, advances, origins);
                return true;
            }
        }

        private bool TryFindScript(char* input, uint length, uint at, bool rtl, char* locale, out ScriptAnalysis script)
        {
            nint* sourceMethods = stackalloc nint[8];
            WriteAnalysisSourceMethods(sourceMethods);
            var source = new AnalysisSource(sourceMethods, input, length, locale, 0, rtl);
            nint* sinkMethods = stackalloc nint[7];
            sinkMethods[0] = (nint)(delegate* unmanaged[Stdcall]<AnalysisSink*, Guid*, nint*, int>)&QuerySink;
            sinkMethods[1] = (nint)(delegate* unmanaged[Stdcall]<AnalysisSink*, uint>)&RetainSink;
            sinkMethods[2] = (nint)(delegate* unmanaged[Stdcall]<AnalysisSink*, uint>)&ReleaseSink;
            sinkMethods[3] = (nint)(delegate* unmanaged[Stdcall]<AnalysisSink*, uint, uint, ScriptAnalysis*, int>)&SetScript;
            sinkMethods[4] = (nint)(delegate* unmanaged[Stdcall]<AnalysisSink*, uint, uint, nint, int>)&SetLineBreakpoints;
            sinkMethods[5] = (nint)(delegate* unmanaged[Stdcall]<AnalysisSink*, uint, uint, byte, byte, int>)&SetBidiLevel;
            sinkMethods[6] = (nint)(delegate* unmanaged[Stdcall]<AnalysisSink*, uint, uint, nint, int>)&SetNumberSubstitution;
            var sink = new AnalysisSink(sinkMethods, at);
            var analyze = (delegate* unmanaged[Stdcall]<nint, AnalysisSource*, uint, uint, AnalysisSink*, int>)Slot(_analyzer, 3);
            int status = analyze(_analyzer, &source, 0, length, &sink);
            script = sink.Script;
            return status >= 0 && sink.HasScript;
        }

        public void Dispose()
        {
            if (_factory == 0) return;
            foreach (var face in _faces) Release(face.Pointer);
            _faces.Clear();
            var unregister = (delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(_factory, 14);
            unregister(_factory, _loader);
            Release(_loader);
            Release(_analyzer);
            Release(_factory);
            _factory = _loader = _analyzer = 0;
        }

        internal sealed class Face(nint pointer)
        {
            internal nint Pointer { get; } = pointer;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ScriptAnalysis(ushort Script, int Shapes);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct GlyphOffset(float Advance, float Ascender);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GlyphRun(nint face, float size, uint count, ushort* glyphs, float* advances,
        GlyphOffset* offsets, int sideways, uint bidi)
    {
        private readonly nint _face = face;
        private readonly float _size = size;
        private readonly uint _count = count;
        private readonly ushort* _glyphs = glyphs;
        private readonly float* _advances = advances;
        private readonly GlyphOffset* _offsets = offsets;
        private readonly int _sideways = sideways;
        private readonly uint _bidi = bidi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AnalysisSink(nint* methods, uint at)
    {
        internal nint* Methods = methods;
        internal uint At = at;
        internal int References = 1;
        internal bool HasScript;
        internal ScriptAnalysis Script;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int QuerySink(AnalysisSink* sink, Guid* id, nint* result)
    {
        *result = 0;
        if (*id != UnknownId && *id != AnalysisSinkId) return unchecked((int)0x80004002);
        *result = (nint)sink;
        Interlocked.Increment(ref sink->References);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint RetainSink(AnalysisSink* sink) => (uint)Interlocked.Increment(ref sink->References);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint ReleaseSink(AnalysisSink* sink) => (uint)Interlocked.Decrement(ref sink->References);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SetScript(AnalysisSink* sink, uint start, uint length, ScriptAnalysis* script)
    {
        if (sink->At >= start && sink->At - start < length)
        {
            sink->HasScript = true;
            sink->Script = *script;
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SetLineBreakpoints(AnalysisSink* sink, uint start, uint count, nint breakpoints) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SetBidiLevel(AnalysisSink* sink, uint start, uint count, byte explicitLevel, byte resolvedLevel) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int SetNumberSubstitution(AnalysisSink* sink, uint start, uint count, nint substitutions) => 0;
}
