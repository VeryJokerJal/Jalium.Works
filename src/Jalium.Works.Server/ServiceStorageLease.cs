namespace Jalium.Works.Server;

internal static class ServiceStorageLease
{
    internal const string FileName = ".queue.lock";

    internal static FileStream Acquire(string root) =>
        new(Path.Combine(root, FileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
}
