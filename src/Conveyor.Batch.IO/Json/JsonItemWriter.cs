using System.Buffers;
using System.Text.Json;
using Conveyor.Batch.Abstractions;
using Conveyor.Batch.Core.Step;

namespace Conveyor.Batch.IO.Json;

/// <summary>
/// Writes items to a JSON array file incrementally using <see cref="Utf8JsonWriter"/>.
/// Each call to <see cref="WriteAsync"/> appends array elements to the in-progress JSON array.
/// Call <see cref="CompleteAsync"/> (or dispose) to finalize and close the array.
/// When a step resumes, the array continues where the last checkpoint left it.
/// </summary>
/// <remarks>
/// Because JSON arrays require a closing bracket, callers should either use
/// <c>await using</c> or call <see cref="CompleteAsync"/> explicitly after all chunks have been written.
/// </remarks>
/// <typeparam name="T">The type of item to serialize.</typeparam>
public sealed class JsonItemWriter<T> : IItemWriter<T>, IItemStream, IAsyncDisposable
{
    private readonly string _filePath;
    private readonly JsonSerializerOptions? _options;
    private FileStream? _fileStream;
    private readonly string _contextKey;
    private readonly ArrayBufferWriter<byte> _buffer = new();
    private Utf8JsonWriter? _jsonWriter;
    private bool _opened;
    private bool _completed;
    private long? _resumeAt;
    private long _position;

    /// <summary>
    /// Initializes a new <see cref="JsonItemWriter{T}"/>.
    /// </summary>
    /// <param name="filePath">Absolute or relative path to the output JSON file.</param>
    /// <param name="options">Optional <see cref="JsonSerializerOptions"/> to control serialization behavior.</param>
    public JsonItemWriter(string filePath, JsonSerializerOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = filePath;
        _options = options;
        // Includes the path so several writers in one step keep separate positions.
        _contextKey = $"JsonItemWriter.position:{filePath}";
    }

    /// <inheritdoc />
    public async ValueTask WriteAsync(
        IReadOnlyList<T> items,
        StepExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (items.Count == 0)
            return;

        EnsureStarted();

        foreach (T item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            JsonSerializer.Serialize(_jsonWriter!, item, _options);
        }

        await FlushAsync(cancellationToken).ConfigureAwait(false);
        _position = _fileStream!.Position;
    }

    /// <inheritdoc />
    public async ValueTask OpenAsync(BatchExecutionContext context, CancellationToken cancellationToken)
    {
        _opened = true;
        if (!context.ContainsKey(_contextKey))
            return;

        await CloseFileAsync().ConfigureAwait(false);
        _completed = false;
        _resumeAt = context.Get<long>(_contextKey);
    }

    /// <inheritdoc />
    public ValueTask UpdateAsync(BatchExecutionContext context, CancellationToken cancellationToken)
    {
        context.Put(_contextKey, _position);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>
    /// No-op: the array is closed by <see cref="CompleteAsync"/> or <see cref="DisposeAsync"/>, so steps
    /// can share a writer.
    /// </remarks>
    public ValueTask CloseAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>
    /// Finalizes the JSON array by writing the closing bracket and flushing the file.
    /// Must be called after all chunks have been written if not using <c>await using</c>.
    /// </summary>
    public async ValueTask CompleteAsync(CancellationToken cancellationToken = default)
    {
        if (_completed)
            return;

        _completed = true;

        // The step had finished in an earlier run, and its file has since been moved.
        if (_resumeAt is not null && !File.Exists(_filePath))
            return;

        // If nothing was written, this still produces a valid empty JSON array.
        EnsureStarted();
        _jsonWriter!.WriteEndArray();
        await FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Finalizes the JSON array and closes the file. Leaves an existing file alone if the writer was
    /// never used, for example because the job launch was refused.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        var used = _opened || _jsonWriter is not null;
        if (!_completed && (used || !File.Exists(_filePath)))
            await CompleteAsync().ConfigureAwait(false);

        await CloseFileAsync().ConfigureAwait(false);
    }

    private async ValueTask CloseFileAsync()
    {
        if (_jsonWriter is not null)
        {
            await _jsonWriter.DisposeAsync().ConfigureAwait(false);
            _jsonWriter = null;
            _buffer.Clear();
        }

        if (_fileStream is not null)
        {
            await _fileStream.DisposeAsync().ConfigureAwait(false);
            _fileStream = null;
        }
    }

    private void EnsureStarted()
    {
        if (_jsonWriter is not null)
            return;

        _fileStream = _resumeAt is { } position
            ? ResumableFile.Open(_filePath, position, FileShare.None)
            : new FileStream(_filePath, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: 4096, useAsync: true);

        _jsonWriter = new Utf8JsonWriter(_buffer, new JsonWriterOptions
        {
            Indented = _options?.WriteIndented ?? false,
            SkipValidation = false
        });

        _jsonWriter.WriteStartArray();

        if (_resumeAt is not null)
        {
            // The file already holds the start of the array. Writing it here and throwing it away puts
            // the writer in the same state, so the next item gets its separating comma.
            _jsonWriter.WriteNullValue();
            _jsonWriter.Flush();
            _buffer.Clear();
            _resumeAt = null;
        }
    }

    private async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        _jsonWriter!.Flush();
        await _fileStream!.WriteAsync(_buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
        await _fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        _buffer.Clear();
    }
}
