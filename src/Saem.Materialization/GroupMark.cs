namespace Saem.Materialization;

/// <summary>
/// Which group a store is, kept in the store itself: one record of a form type of its own, <see cref="FormType"/>, that names
/// the group. What reaches the store — its address and its secret — is a deployment's setting, and nothing in an edge says
/// whose it is; without the mark, a pass set up with another group's store would retire that group's edges and file its own.
/// <para>
/// A write needs the store to be its group's (<see cref="OwnAsync"/>): one marked as another group's is refused; one that holds
/// nothing is marked before anything else is written; one that holds something and names no group is refused too, since
/// whose it is cannot be told from what it holds — its operator says so once (<see cref="ClaimAsync"/>). A read is refused only
/// where the store names another group (<see cref="RequireAsync"/>).
/// </para>
/// </summary>
public sealed class GroupMark
{
    /// <summary>The form type the mark is filed under — one record, naming the group.</summary>
    public const string FormType = "group_store";

    /// <summary>The table the mark projects into.</summary>
    public const string TableName = "saem_group_store";

    private const string Key = "group";

    private static readonly string[] Fields = ["group_name"];

    /// <summary>What makes an unmarked store somebody's: a pass that ran, or anything a pass, a fit or a person left.</summary>
    private static readonly string[] Holdings =
    [
        FormbaseEdgeStore.FormType,
        FormbaseEdgeStore.PassFormType,
        FormbaseIdentityStore.CanonicalFormType,
        FormbaseIdentityStore.GroundFormType,
        FormbaseIdentityStore.FitFormType,
    ];

    private readonly string _group;
    private readonly FormbaseForms _forms;
    private readonly Func<string, Exception> _fail;

    // Only a mark that names this group is remembered: a store without one may be marked at any time, as another group's too.
    private volatile bool _confirmed;

    /// <param name="group">The group the caller takes the store for.</param>
    /// <param name="http">A client whose <see cref="HttpClient.BaseAddress"/> is the store's Formbase. The caller owns its lifetime.</param>
    /// <param name="formbaseNamespace">The Formbase namespace to address; omitted, the instance's own.</param>
    public GroupMark(string group, HttpClient http, string? formbaseNamespace = null)
        : this(group, new FormbaseForms(http, formbaseNamespace, message => new GroupMarkException(message)), message => new GroupMarkException(message))
    {
    }

    internal GroupMark(string group, FormbaseForms forms, Func<string, Exception> fail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(group);
        _group = group;
        _forms = forms;
        _fail = fail;
    }

    /// <summary>
    /// Marks the store as the group's, whatever it holds. One already marked as another group's is taken over only when
    /// <paramref name="from"/> names that group — a group that was renamed keeps its store, and the judgments in it.
    /// </summary>
    /// <returns>The group the store was marked as before; null when it named none.</returns>
    /// <exception cref="GroupMarkException">The store is another group's than <paramref name="from"/> says.</exception>
    public async Task<string?> ClaimAsync(string? from, CancellationToken cancellationToken = default)
    {
        var marked = await MarkedAsync(cancellationToken).ConfigureAwait(false);
        if (marked == _group)
        {
            return marked;
        }

        if (marked != from)
        {
            throw _fail(marked is null
                ? $"The store names no group, so it is not taken over from '{from}'."
                : $"The store belongs to the group '{marked}', not '{_group}'. If that group was renamed to '{_group}', name the group the store belongs to now (--from).");
        }

        await FileAsync(cancellationToken).ConfigureAwait(false);
        return marked;
    }

    /// <summary>Refuses a store marked as another group's; one that names none is read.</summary>
    internal async Task RequireAsync(CancellationToken cancellationToken)
    {
        if (!_confirmed)
        {
            Confirm(await MarkedAsync(cancellationToken).ConfigureAwait(false));
        }
    }

    /// <summary>Makes sure the store is the group's before it is written: marks one that holds nothing, refuses any other that does not name the group.</summary>
    internal async Task OwnAsync(CancellationToken cancellationToken)
    {
        await RequireAsync(cancellationToken).ConfigureAwait(false);
        if (_confirmed)
        {
            return;
        }

        foreach (var formType in Holdings)
        {
            var skipped = 0;
            var held = await _forms.HeldAsync(formType, "", [], cancellationToken, readOn: count => skipped = count, atMost: 1).ConfigureAwait(false);
            if (held.Count > 0 || skipped > 0)
            {
                throw _fail(
                    $"The store holds '{formType}' and names no group, so whether it belongs to '{_group}' cannot be told; nothing was written. " +
                    $"If it does, say so once: saem-materialize claim --group {_group} --store <url>.");
            }
        }

        await FileAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Confirm(string? marked)
    {
        if (marked is not null && marked != _group)
        {
            throw _fail($"The store belongs to the group '{marked}', not '{_group}': check which store the group is set up with. Nothing was read from it or written to it.");
        }

        _confirmed = marked is not null;
    }

    private async Task<string?> MarkedAsync(CancellationToken cancellationToken)
    {
        var held = await _forms.HeldAsync(FormType, "", Fields, cancellationToken).ConfigureAwait(false);
        return held.TryGetValue(Key, out var mark) ? mark[0] : null;
    }

    private async Task FileAsync(CancellationToken cancellationToken)
    {
        await _forms.DeclareAsync(FormType, TableName, Fields, cancellationToken).ConfigureAwait(false);
        await _forms.FileAsync(FormType, Key, Fields, [_group], "Marking the store", cancellationToken).ConfigureAwait(false);
        await _forms.ProjectAsync(FormType, "Projecting the store's mark", cancellationToken).ConfigureAwait(false);
        _confirmed = true;
    }
}

/// <summary>The store is not the group's to claim, or could not be marked.</summary>
public sealed class GroupMarkException : Exception
{
    public GroupMarkException()
    {
    }

    public GroupMarkException(string message)
        : base(message)
    {
    }

    public GroupMarkException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
