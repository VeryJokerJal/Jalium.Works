using Jalium.UI;

namespace Jalium.Works.Desktop;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (Environment.GetEnvironmentVariable("JALIUM_WORKS_TRACE") == "1")
            System.Diagnostics.Trace.Listeners.Add(new System.Diagnostics.TextWriterTraceListener(Console.Error));
        var builder = AppBuilder.CreateBuilder(args);
        using var host = builder.Build();
        host.UseApplication<WorksApplication>();
        return host.Run(args);
    }
}
