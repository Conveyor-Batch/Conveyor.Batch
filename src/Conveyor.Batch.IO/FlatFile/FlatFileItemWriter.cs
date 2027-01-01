using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Step;

namespace Conveyor.Batch.IO.FlatFile;

/// <summary>
/// Writes items to a delimited flat file, converting each item to a line string via a user-supplied formatter.
/// The file is opened lazily on the first write and flushed after each chunk. When a step resumes, writing
/// continues where the last checkpoint left the file.
/// </summary>
/// <typeparam name="T">The type of item to write.</typeparam>
public sealed class FlatFileItemWriter<T> : IItemWriter<T>, IItemStream, IAsyncDisposable
{
    private readonly string _filePath;
    private readonly Func<T, string> _lineFormatter;
    private readonly bool _append;
    private readonly string _contextKey;
    private StreamWriter? _writer;
    private long? _resumeAt;
    private long _position;

    /// <summary>
    /// Initializes a new <see cref="FlatFileItemWriter{T}"/>.
    /// </summary>
    /// <param name="filePath">Absolute or relative path to the output file.</param>
    /// <param name="lineFormatter">Function that converts an item to a line string.</param>
    /// <param name="append">
    /// When <see langword="true"/>, new items are appended to an existing file.
    /// When <see langword="false"/> (the default), the file is overwritten.
    /// A step that resumes continues its own output either way.
    /// </param>
    public FlatFileItemWriter(string filePath, Func<T, string> lineFormatter, bool append = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(lineFormatter);

        _filePath = filePath;
        _lineFormatter = lineFormatter;
        _append = append;
        // Includes the path so several writers in one step keep separate positions.
        _contextKey = $"FlatFileItemWriter.position:{filePath}";
    }

    /// <inheritdoc />
    public async ValueTask WriteAsync(
        IReadOnlyList<T> items,
        StepExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (items.Count == 0)
            return;

        _writer ??= OpenFile();

        foreach (T item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _writer.WriteLineAsync(_lineFormatter(item)).ConfigureAwait(false);
        }

        await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        _position = _writer.BaseStream.Position;
    }

    /// <inheritdoc />
    public async ValueTask OpenAsync(BatchExecutionContext context, CancellationToken cancellationToken)
    {
        if (!context.ContainsKey(_contextKey))
            return;

        await CloseFileAsync().ConfigureAwait(false);
        _resumeAt = context.Get<long>(_contextKey);
    }

    /// <inheritdoc />
    public ValueTask UpdateAsync(BatchExecutionContext context, CancellationToken cancellationToken)
    {
        context.Put(_contextKey, _position);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>No-op: the file stays open until <see cref="DisposeAsync"/>, so steps can share a writer.</remarks>
    public ValueTask CloseAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>
    /// Flushes and closes the underlying file stream.
    /// </summary>
    public ValueTask DisposeAsync() => CloseFileAsync();

    private StreamWriter OpenFile()
    {
        if (_resumeAt is not { } position)
            return new StreamWriter(_filePath, append: _append);

        _resumeAt = null;
        return new StreamWriter(ResumableFile.Open(_filePath, position, FileShare.Read));
    }

    private async ValueTask CloseFileAsync()
    {
        if (_writer is not null)
        {
            await _writer.DisposeAsync().ConfigureAwait(false);
            _writer = null;
        }
    }
}
