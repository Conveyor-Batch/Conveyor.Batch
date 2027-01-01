using Conveyor.Batch.Abstractions;

namespace Conveyor.Batch.Core.Engine;

/// <summary>Drives the <see cref="IItemStream"/> lifecycle of a step's reader and writer.</summary>
internal sealed class StepStreams(object reader, object writer)
{
    private readonly IItemStream? _reader = reader as IItemStream;
    private readonly IItemStream? _writer = ReferenceEquals(reader, writer) ? null : writer as IItemStream;

    /// <summary>Whether the step can resume. Without a reader position, every item is read again.</summary>
    public bool CanCheckpoint => _reader is not null;

    public async ValueTask OpenAsync(BatchExecutionContext context, CancellationToken cancellationToken)
    {
        if (_reader is not null)
            await _reader.OpenAsync(context, cancellationToken).ConfigureAwait(false);

        // A reader that starts over needs a writer that starts over, or the output is duplicated.
        if (_writer is not null)
            await _writer.OpenAsync(CanCheckpoint ? context : new BatchExecutionContext(), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask UpdateAsync(BatchExecutionContext context, CancellationToken cancellationToken)
    {
        // Writer first: if the reader's update then fails, a chunk is repeated rather than lost.
        if (_writer is not null)
            await _writer.UpdateAsync(context, cancellationToken).ConfigureAwait(false);

        if (_reader is not null)
            await _reader.UpdateAsync(context, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask CloseAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_reader is not null)
                await _reader.CloseAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (_writer is not null)
                await _writer.CloseAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
