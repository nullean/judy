namespace Nullean.Judy.Running;

/// <summary>
/// A target whose index settings (analysis, scoring) can be tried on a copy of the data, so the live index is never changed to find
/// out whether a setting helps. A setting is named <c>attribute.setting</c>, for example <c>product_name.stemming</c>.
/// </summary>
public interface ISchemaTunable
{
	/// <summary>What a branch costs and how it ends, as one sentence for the dry run.</summary>
	string BranchNote { get; }

	/// <summary>The value each setting has now, as text (<c>off</c> when the attribute does not use the setting at all).</summary>
	/// <exception cref="FormatException">An attribute does not exist.</exception>
	Task<IReadOnlyDictionary<string, string>> CurrentSettingsAsync(IReadOnlyList<string> settings, CancellationToken cancellationToken);

	/// <summary>
	/// Copies the data into a branch, changes these settings on the branch, and waits until searches use them. The live index is not touched.
	/// </summary>
	/// <param name="settings">The settings to change, by name, with the new value as text.</param>
	/// <param name="probes">Searches that tell when the change has taken effect: the results stop changing.</param>
	/// <param name="timeout">How long to wait for the change to take effect.</param>
	/// <param name="cancellationToken">Cancels the wait; the branch is still deleted.</param>
	Task<SchemaBranch> BranchWithAsync(
		IReadOnlyDictionary<string, string> settings,
		IReadOnlyList<SearchRequest> probes,
		TimeSpan timeout,
		CancellationToken cancellationToken
	);

	/// <summary>Changes these settings on the live index. The index rebuilds in the background.</summary>
	Task ApplyAsync(IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken);
}

/// <summary>A copy of the data with changed settings. Disposing it deletes the copy.</summary>
public sealed class SchemaBranch(ISearchTarget target, string? note, Func<ValueTask> delete) : IAsyncDisposable
{
	/// <summary>The target that searches the branch.</summary>
	public ISearchTarget Target { get; } = target;

	/// <summary>A caution to show with the result, or null when the change took effect as expected.</summary>
	public string? Note { get; } = note;

	/// <inheritdoc />
	public async ValueTask DisposeAsync()
	{
		await delete().ConfigureAwait(false);
		await Target.DisposeAsync().ConfigureAwait(false);
	}
}
