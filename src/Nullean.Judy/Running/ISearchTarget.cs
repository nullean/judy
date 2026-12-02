namespace Nullean.Judy.Running;

/// <summary>One search to run: what the user typed, how many results to ask for, and the target's tuning parameters.</summary>
/// <param name="Query">What the user typed.</param>
/// <param name="Size">How many results to ask for.</param>
/// <param name="Params">Tuning parameters from the configuration, available to templates and builders.</param>
/// <param name="QueryId">The judged query's id, for targets that key on it.</param>
public sealed record SearchRequest(string Query, int Size, IReadOnlyDictionary<string, string> Params, string? QueryId = null);

/// <summary>A returned document.</summary>
/// <param name="Id">The document id, as configured for the target.</param>
/// <param name="Title">A title for reports and the LLM judge.</param>
/// <param name="Text">Text for the LLM judge.</param>
/// <param name="Score">The engine's score, when it gives one.</param>
public sealed record Hit(string Id, string? Title, string? Text, double? Score);

/// <summary>The outcome of one search.</summary>
/// <param name="Hits">The documents in rank order.</param>
/// <param name="Mode">How the target says it retrieved: lexical, semantic or hybrid. Null leaves it to judy to work out from the request.</param>
/// <param name="RequestJson">The request that was sent, when judy can see it; recorded so a change in ranking can be told from a change in the query.</param>
public sealed record SearchOutcome(IReadOnlyList<Hit> Hits, string? RequestJson, string? Mode = null);

/// <summary>Something that answers a query with a ranked list of documents.</summary>
public interface ISearchTarget : IAsyncDisposable
{
	/// <summary>The name in the configuration.</summary>
	string Name { get; }

	/// <summary>Runs one search.</summary>
	Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken);
}

/// <summary>A target that wraps a delegate, for tests and for calling a service in process.</summary>
public sealed class DelegateTarget(string name, Func<SearchRequest, CancellationToken, Task<SearchOutcome>> search) : ISearchTarget
{
	/// <inheritdoc />
	public string Name { get; } = name;

	/// <inheritdoc />
	public Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken) => search(request, cancellationToken);

	/// <inheritdoc />
	public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
