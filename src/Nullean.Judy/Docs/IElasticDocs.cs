namespace Nullean.Judy.Docs;

/// <summary>What a call to the Elastic docs gave back. It never throws: a docs service that is down is a result, not a crash.</summary>
/// <param name="Value">The answer, or null when the service was unavailable.</param>
/// <param name="Unavailable">Why there is no answer, in a line a person can read, or null.</param>
/// <param name="Partial">True when the answer is the text received before the stream broke.</param>
public sealed record DocsOutcome<T>(T? Value, string? Unavailable, bool Partial = false)
{
	/// <summary>True when there is an answer.</summary>
	public bool Available => Unavailable is null;

}

/// <summary>Makes <see cref="DocsOutcome{T}"/> values.</summary>
public static class DocsOutcome
{
	/// <summary>An answer.</summary>
	public static DocsOutcome<T> Ok<T>(T value, bool partial = false) => new(value, null, partial);

	/// <summary>No answer, and why.</summary>
	public static DocsOutcome<T> Down<T>(string reason) => new(default, reason);
}

/// <summary>A page the docs search returned.</summary>
/// <param name="Url">The page's URL.</param>
/// <param name="Title">The page's title.</param>
/// <param name="Description">The page's short description, or an empty string.</param>
public sealed record DocsPage(string Url, string Title, string Description);

/// <summary>
/// The Elastic documentation: its search, its pages as markdown and its AI assistant. This is an external service, so what judy sends it is
/// public text only: a question about Elasticsearch in general, never an index name, a query, a field value or a cluster URL.
/// </summary>
public interface IElasticDocs
{
	/// <summary>Searches the docs.</summary>
	Task<DocsOutcome<IReadOnlyList<DocsPage>>> SearchAsync(string query, int size, CancellationToken cancellationToken);

	/// <summary>Reads one docs page as markdown. <paramref name="path"/> is <c>/docs/...</c> or a full elastic.co URL.</summary>
	Task<DocsOutcome<string>> ReadAsync(string path, CancellationToken cancellationToken);

	/// <summary>Asks the docs assistant a question and returns its answer.</summary>
	Task<DocsOutcome<string>> AskAsync(string question, CancellationToken cancellationToken);
}
