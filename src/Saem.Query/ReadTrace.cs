namespace Saem.Query;

/// <summary>What became of one record a walk asked a source for.</summary>
/// <param name="Type">The declared entity type.</param>
/// <param name="Key">The record's key as its type spells keys — the one spelling a walk uses for it, however a caller wrote it.</param>
/// <param name="Status"><see cref="ReadStatus"/>.</param>
public sealed record ReadAttempt(string Type, string Key, string Status);

/// <summary>The statuses of a <see cref="ReadAttempt"/>.</summary>
public static class ReadStatus
{
    /// <summary>The source returned the record to saem as the person.</summary>
    public const string Read = "read";

    /// <summary>
    /// The source returned nothing to the person — the record may not exist or may not be theirs. Also what a declared source shows a
    /// person outside its group: there it was not asked at all.
    /// </summary>
    public const string NotVisible = "notVisible";

    /// <summary>The read did not complete: the source failed, answered ambiguously, or the lookup was stopped while it was out.</summary>
    public const string Failed = "failed";
}

/// <summary>
/// The records a walk asked its sources for, in the order it asked — kept as the walk goes, so it is there however the walk
/// ends: answered, refused, stopped or failed. What a call's audit says was reached is this and nothing inferred from the
/// answer, which can only name what the walk returned. It may be read while the walk still runs: a caller that stops waiting
/// for a walk reads what it had asked for by then, the record it was out for included.
/// </summary>
public sealed class ReadTrace
{
    private readonly Lock _gate = new();
    private readonly List<ReadAttempt> _attempts = [];
    private ReadAttempt? _out;

    /// <summary>
    /// Each record the walk asked for, once per status, in the order first asked — as of now. A record whose read is still out
    /// has not come back, so it is <see cref="ReadStatus.Failed"/>.
    /// </summary>
    public IReadOnlyList<ReadAttempt> Attempts
    {
        get
        {
            lock (_gate)
            {
                return _out is { } waiting && !_attempts.Contains(waiting) ? [.. _attempts, waiting] : [.. _attempts];
            }
        }
    }

    /// <summary>The walk is about to ask a source for a record; what became of it is told by <see cref="Add"/>.</summary>
    internal void Ask(string type, string key)
    {
        lock (_gate)
        {
            _out = new ReadAttempt(type, key, ReadStatus.Failed);
        }
    }

    /// <summary>What was asked for names no record, so none was asked for.</summary>
    internal void Withdraw()
    {
        lock (_gate)
        {
            _out = null;
        }
    }

    internal void Add(string type, string key, string status)
    {
        lock (_gate)
        {
            _out = null;
            var attempt = new ReadAttempt(type, key, status);
            if (!_attempts.Contains(attempt))
            {
                _attempts.Add(attempt);
            }
        }
    }
}
