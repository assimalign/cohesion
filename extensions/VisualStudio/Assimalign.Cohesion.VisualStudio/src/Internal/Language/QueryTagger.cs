using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.Extensibility.Editor;

using Assimalign.Cohesion.Ide;
using TextRange = Microsoft.VisualStudio.Extensibility.Editor.TextRange;

namespace Assimalign.Cohesion.VisualStudio.Internal;

internal sealed class QueryTagger : TextViewTagger<ClassificationTag>
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private ShellSession _session = null!;
    private CancellationTokenSource? _pending;
    private Snapshot? _last;
    // Minimum untouched lengths across all edits since the last successful update.
    private int _prefix = int.MaxValue;
    private int _suffix = int.MaxValue;
    private bool _disposed;

    public override void Initialize(ITextViewTaggerProvider<ClassificationTag> taggerProvider, Uri documentUri)
    {
        base.Initialize(taggerProvider, documentUri);
        _session = ((QueryTaggerProvider)taggerProvider).Session;
    }

    protected override Task OnRequestTagsAsync(NormalizedTextRangeCollection requestedRanges, bool recalculateAll,
        CancellationToken cancellationToken = default)
        => requestedRanges.TextDocumentSnapshot is { } snapshot
            ? RefreshAsync(snapshot, requestedRanges, recalculateAll, null, cancellationToken) : Task.CompletedTask;

    protected override Task OnTextViewChangedAsync(TextViewChangedArgs args, CancellationToken cancellationToken = default)
    {
        // VS serializes callbacks. Let the next edit cancel the delay and any outstanding host request.
        _ = RefreshAsync(args.AfterTextView.Document, null, false, args, cancellationToken);
        return Task.CompletedTask;
    }

    private async Task RefreshAsync(ITextDocumentSnapshot document, NormalizedTextRangeCollection? request,
        bool recalculateAll, TextViewChangedArgs? change, CancellationToken cancellationToken = default)
    {
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = pending.Token;
        int prefix, suffix;
        Task cancelled;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            cancelled = _pending?.CancelAsync() ?? Task.CompletedTask;
            _pending = pending;
            if (change is not null)
            {
                // Comparing strings alone cannot locate an insertion between repeated tokens.
                foreach (var edit in change.Edits)
                {
                    _prefix = Math.Min(_prefix, edit.Range.Start.Offset);
                    _suffix = Math.Min(_suffix, change.BeforeTextView.Document.Length - edit.Range.End.Offset);
                }
                if (change.Edits.Count == 0)
                {
                    _prefix = _suffix = 0;
                }
            }
            prefix = _prefix;
            suffix = _suffix;
        }
        try
        {
            await cancelled.ConfigureAwait(false);
            if (request is null)
            {
                await Task.Delay(120, token).ConfigureAwait(false);
            }
            await _writer.WaitAsync(token).ConfigureAwait(false);
            try
            {
                string text = string.Create(document.Length, document.Text, (span, range) => range.CopyTo(span));
                var previous = _last;
                bool edited = prefix != int.MaxValue || previous is not null && previous.Text != text;
                var current = !recalculateAll && !edited && previous is not null ? previous
                    : new Snapshot(text, await _session.ClassifyAsync(document.Uri, text, token).ConfigureAwait(false));
                token.ThrowIfCancellationRequested();

                // An edit may affect an earlier alias or a later block comment. Compare complete
                // snapshots but only replace the changed portion of the requested ranges.
                var ranges = request;
                if (edited)
                {
                    ranges = await GetAllRequestedRangesAsync(document, token).ConfigureAwait(false);
                    if (previous is not null && request is null)
                    {
                        var (start, length) = ChangedRange(previous, current, prefix, suffix);
                        ranges = ranges.Intersect([new TextRange(document, start, length)]);
                    }
                }
                if (ranges is { Count: > 0 })
                {
                    await UpdateTagsAsync(ranges, Tags(document, ranges, current.Tokens), token).ConfigureAwait(false);
                }
                lock (_gate)
                {
                    if (_pending == pending)
                    {
                        _last = current;
                        _prefix = _suffix = int.MaxValue;
                    }
                }
            }
            finally
            {
                _writer.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Superseded snapshot or closed view.
        }
        catch (Exception error) when (ShellSession.IsSessionError(error))
        {
            // ShellSession owns the disconnect message and Restart action.
        }
        finally
        {
            lock (_gate)
            {
                if (_pending == pending)
                {
                    _pending = null;
                }
            }
        }
    }

    private static IEnumerable<TaggedTrackingTextRange<ClassificationTag>> Tags(ITextDocumentSnapshot document,
        NormalizedTextRangeCollection ranges, IReadOnlyList<LanguageToken> tokens)
    {
        int index = 0;
        foreach (var token in tokens)
        {
            while (index < ranges.Count && ranges[index].End.Offset <= token.Start)
            {
                index++;
            }
            if (index == ranges.Count)
            {
                yield break;
            }
            if (token.Start + token.Length > ranges[index].Start.Offset)
            {
                yield return new(new(document, token.Start, token.Length, TextRangeTrackingMode.ExtendNone),
                    new(QueryClassifications.Map(token.Kind)));
            }
        }
    }

    internal sealed record Snapshot(string Text, IReadOnlyList<LanguageToken> Tokens);

    internal static (int Start, int Length) ChangedRange(Snapshot before, Snapshot after, int prefix, int suffixLength)
    {
        int delta = after.Text.Length - before.Text.Length;
        int suffix = after.Text.Length - suffixLength;
        int start = 0;
        for (int i = 0; i < Math.Min(before.Tokens.Count, after.Tokens.Count); i++)
        {
            var token = after.Tokens[i];
            if (token.Start + token.Length > prefix || before.Tokens[i] != token)
            {
                break;
            }
            start = token.Start + token.Length;
        }
        int end = after.Text.Length;
        for (int i = 1; i <= Math.Min(before.Tokens.Count, after.Tokens.Count); i++)
        {
            var token = after.Tokens[^i];
            if (token.Start < suffix || before.Tokens[^i] != token with { Start = token.Start - delta })
            {
                break;
            }
            end = token.Start;
        }
        return (start, end - start);
    }

    public override void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _pending?.Cancel();
        }
        base.Dispose();
    }
}
