using System.Text.Json.Nodes;

namespace Nullean.Judy.Running;

/// <summary>What Elasticsearch said about one document and a query.</summary>
/// <param name="DocId">The id judy asked about.</param>
/// <param name="InIndex">Whether a document with that id exists.</param>
/// <param name="Index">The concrete index the document is in.</param>
/// <param name="EsId">The Elasticsearch <c>_id</c> of the document.</param>
/// <param name="Matched">Whether the query matches the document; null when the explain call failed.</param>
/// <param name="Response">The answer of <c>_explain</c>.</param>
/// <param name="Detail">A note: more than one document has the id, or why the call failed.</param>
public sealed record DocExplanation(string DocId, bool InIndex, string? Index, string? EsId, bool? Matched, JsonNode? Response, string? Detail = null);

/// <summary>A target that can explain why a document scores as it does for a query, with Elasticsearch's <c>_explain</c>.</summary>
public interface IDocExplain
{
	/// <summary>Finds the document by the id field and explains the query for it.</summary>
	/// <param name="query">The <c>query</c> of the request the target ran.</param>
	/// <param name="docId">The id as the index holds it.</param>
	/// <param name="cancellationToken">Cancels the calls.</param>
	Task<DocExplanation> ExplainAsync(JsonNode query, string docId, CancellationToken cancellationToken);
}
