using Jalium.UI;
using Jalium.Works.Sdk;

namespace Jalium.Works.Desktop;

internal static class Program
{
    internal static WorksDisplayProfile DisplayProfile { get; private set; } = new();
    internal static DisplayLaunch DisplayStart { get; private set; }

    [STAThread]
    private static int Main(string[] args)
    {
#if WORKS_VERIFY_SOURCE_PDF_PNG
        if (args is ["--source-pdf-png"])
        {
            SourcePdfPngExample.VerifyAsync(CancellationToken.None).GetAwaiter().GetResult();
            return 0;
        }
#endif
        if (Environment.GetEnvironmentVariable("JALIUM_WORKS_TRACE") == "1")
            System.Diagnostics.Trace.Listeners.Add(new System.Diagnostics.TextWriterTraceListener(Console.Error));
        DisplayProfile = WorksDisplayProfile.Read(new WorkspaceStorage().DisplayPath);
        DisplayStart = DisplayProfile.ChooseLaunch(Environment.GetEnvironmentVariable("JALIUM_RENDER_BACKEND"));
        if (DisplayStart is DisplayLaunch.PreferSoftware or DisplayLaunch.SoftwareOnce)
            Environment.SetEnvironmentVariable("JALIUM_RENDER_BACKEND", "software");
        var builder = AppBuilder.CreateBuilder(args);
        using var host = builder.Build();
        host.UseApplication<WorksApplication>();
        return host.Run(args);
    }
}
