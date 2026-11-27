namespace Jalium.Works.Mail;

internal static class MailLocalFiles
{
    internal static async Task<FileStream> AcquireAsync(string path, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 80) { await Task.Delay(50, token).ConfigureAwait(false); }
        }
    }

    internal static async Task WriteAtomicAsync(string path, Func<FileStream, CancellationToken, Task> write, CancellationToken token)
    {
        string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None, 32768, useAsync: true))
            {
                await write(output, token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(pending, path, overwrite: true);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }
}
