namespace Conveyor.Batch.IO;

internal static class ResumableFile
{
    /// <summary>
    /// Opens <paramref name="filePath"/> to continue at <paramref name="position"/>, dropping anything
    /// after it: output from a chunk whose checkpoint was never saved, which will be written again.
    /// </summary>
    internal static FileStream Open(string filePath, long position, FileShare share)
    {
        var length = File.Exists(filePath) ? new FileInfo(filePath).Length : 0;
        if (length < position)
            throw new InvalidOperationException(
                $"Cannot resume writing '{filePath}': the last checkpoint is at byte {position}, but the file has {length}. " +
                "Continuing would lose the earlier output. Restore the file, or start a new run with different job parameters.");

        var stream = new FileStream(filePath, FileMode.Open, FileAccess.Write, share, bufferSize: 4096, useAsync: true);
        stream.SetLength(position);
        stream.Seek(0, SeekOrigin.End);
        return stream;
    }
}
