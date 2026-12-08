using System.Text.Json.Nodes;

namespace Nullean.Judy.Running;

/// <summary>What <see cref="IDocEvidence"/> should look at.</summary>
/// <param name="Analyze">Run <c>_analyze</c>, <c>_termvectors</c> and <c>_validate/query</c>. Query rules and synonym sets are checked either way, when the request or the index names them.</param>
/// <param name="MaxFields">The most fields to analyze.</param>
public sealed record EvidenceOptions(bool Analyze = true, int MaxFields = 4);

/// <summary>A target that can gather evidence for why a document does or does not match a query: how the query is analyzed, which terms the document has, what the query rewrites to.</summary>
public interface IDocEvidence
{
	/// <summary>
	/// Gathers the evidence as text for a person and a model. A call the cluster refuses becomes a line in the text; this method does not throw for it.
	/// </summary>
	/// <param name="query">The <c>query</c> of the request the target ran.</param>
	/// <param name="doc">What <c>_explain</c> found for the wanted document, or null when it was not looked up.</param>
	/// <param name="options">What to gather.</param>
	/// <param name="cancellationToken">Cancels the calls.</param>
	Task<string> GatherAsync(JsonNode query, DocExplanation? doc, EvidenceOptions options, CancellationToken cancellationToken);
}
