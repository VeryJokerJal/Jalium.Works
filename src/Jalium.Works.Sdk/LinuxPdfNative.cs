#if !WINDOWS
using System.Runtime.InteropServices;

namespace Jalium.Works.Sdk;

internal static class LinuxPdfNative
{
    private const string Poppler = "libpoppler-glib.so.8";
    private const string Glib = "libglib-2.0.so.0";
    private const string GObject = "libgobject-2.0.so.0";
    private const string Cairo = "libcairo.so.2";

    [DllImport(Glib, EntryPoint = "g_bytes_new")]
    internal static extern nint NewBytes([In] byte[] bytes, nuint size);
    [DllImport(Glib, EntryPoint = "g_bytes_unref")]
    internal static extern void UnrefBytes(nint bytes);
    [DllImport(Glib, EntryPoint = "g_error_free")]
    internal static extern void FreeError(nint error);
    [DllImport(GObject, EntryPoint = "g_object_unref")]
    internal static extern void UnrefObject(nint value);

    [DllImport(Poppler, EntryPoint = "poppler_document_new_from_bytes")]
    internal static extern nint OpenDocument(nint bytes, [MarshalAs(UnmanagedType.LPUTF8Str)] string? password, out nint error);
    [DllImport(Poppler, EntryPoint = "poppler_document_get_n_pages")]
    internal static extern int PageCount(nint document);
    [DllImport(Poppler, EntryPoint = "poppler_document_get_page")]
    internal static extern nint GetPage(nint document, int index);
    [DllImport(Poppler, EntryPoint = "poppler_page_get_size")]
    internal static extern void GetSize(nint page, out double width, out double height);
    [DllImport(Poppler, EntryPoint = "poppler_page_render")]
    internal static extern void Render(nint page, nint context);
    [DllImport(Poppler, EntryPoint = "poppler_page_render_for_printing")]
    internal static extern void RenderForPrint(nint page, nint context);

    [DllImport(Cairo, EntryPoint = "cairo_image_surface_create")]
    internal static extern nint ImageSurface(int format, int width, int height);
    [DllImport(Cairo, EntryPoint = "cairo_surface_status")]
    internal static extern int SurfaceStatus(nint surface);
    [DllImport(Cairo, EntryPoint = "cairo_surface_flush")]
    internal static extern void FlushSurface(nint surface);
    [DllImport(Cairo, EntryPoint = "cairo_image_surface_get_data")]
    internal static extern nint GetImageData(nint surface);
    [DllImport(Cairo, EntryPoint = "cairo_image_surface_get_stride")]
    internal static extern int GetImageStride(nint surface);
    [DllImport(Cairo, EntryPoint = "cairo_surface_destroy")]
    internal static extern void DestroySurface(nint surface);
    [DllImport(Cairo, EntryPoint = "cairo_create")]
    internal static extern nint CreateContext(nint surface);
    [DllImport(Cairo, EntryPoint = "cairo_status")]
    internal static extern int ContextStatus(nint context);
    [DllImport(Cairo, EntryPoint = "cairo_set_source_rgb")]
    internal static extern void SetSource(nint context, double red, double green, double blue);
    [DllImport(Cairo, EntryPoint = "cairo_paint")]
    internal static extern void Paint(nint context);
    [DllImport(Cairo, EntryPoint = "cairo_scale")]
    internal static extern void Scale(nint context, double x, double y);
    [DllImport(Cairo, EntryPoint = "cairo_translate")]
    internal static extern void Translate(nint context, double x, double y);
    [DllImport(Cairo, EntryPoint = "cairo_destroy")]
    internal static extern void DestroyContext(nint context);
}
#endif
