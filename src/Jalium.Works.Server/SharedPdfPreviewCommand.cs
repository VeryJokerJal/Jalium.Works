using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;

namespace Jalium.Works.Server;

internal enum SharedPdfPreviewMode { PageOnly, ReviewMarks }

internal static class SharedPdfPreviewCommand
{
    internal const string Name = "_shared-pdf-preview";
    internal const int UnsupportedExitCode = 6;

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [Name, var input, var output, "page" or "review"] ||
            string.IsNullOrWhiteSpace(input) || !string.Equals(Path.GetExtension(output), ".pdf", StringComparison.OrdinalIgnoreCase))
            return 2;

        string modeArgument = args[3];
        var mode = modeArgument == "page" ? SharedPdfPreviewMode.PageOnly : SharedPdfPreviewMode.ReviewMarks;
        using var interruption = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            interruption.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            WorkerArtifactOutputLimit.ConfigureFromEnvironment();
            PdfDocument preview;
            int pages;
            try { (preview, pages) = await RenderAsync(input, mode, interruption.Token); }
            catch (Exception error) when (error is InvalidDataException or OfficePasswordRequiredException or NativeSchemaException or
                (NotSupportedException and not PlatformNotSupportedException))
            {
                return UnsupportedExitCode;
            }

            await AtomicFile.WriteAsync(output, preview.Bytes.AsMemory(), overwrite: false, interruption.Token);
            Console.WriteLine(FormattableString.Invariant($"{{\"pageCount\":{pages},\"mode\":\"{modeArgument}\"}}"));
            return 0;
        }
        catch (OperationCanceledException) when (interruption.IsCancellationRequested) { return 130; }
        catch (WorkerOutputLimitException)
        {
            Console.Error.WriteLine(WorkerArtifactOutputLimit.ErrorCode);
            return WorkerArtifactOutputLimit.ExitCode;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.Error.WriteLine("SHARE_PREVIEW_WORKER_FAILED");
            return 1;
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    private static async Task<(PdfDocument Preview, int PageCount)> RenderAsync(string path, SharedPdfPreviewMode mode,
        CancellationToken token)
    {
        PdfDocument source;
        await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 65_536, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var session = await DocumentStore.OpenAsync(input, "preview.pdf", readOnly: true,
                maximumBytes: PdfPageComposer.MaximumBytes, cancellationToken: token);
            source = session.Snapshot.Document as PdfDocument ?? throw new InvalidDataException();
        }

        var pageOnly = await PdfPageComposer.CreatePagePreviewAsync(source, token);
        int pageCount = await PdfPageComposer.GetPageCountAsync(pageOnly, token);
        if (mode == SharedPdfPreviewMode.ReviewMarks)
        {
            try
            {
                var reviewed = await PdfAnnotationFile.BuildReviewPreviewAsync(source, pageOnly, token);
                if (await PdfPageComposer.GetPageCountAsync(reviewed, token) == pageCount)
                    return (reviewed, pageCount);
            }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException or InvalidOperationException)
            {
                // Keep the sanitized page rendition when a legacy review mark cannot be redrawn.
            }
        }
        return (pageOnly, pageCount);
    }
}
