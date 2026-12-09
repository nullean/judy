using System.Globalization;
using System.Text;
using Nullean.Judy.Judging;

namespace Nullean.Judy.Advising;

/// <summary>What the model is told about one query, one document and the document it ranks below.</summary>
/// <param name="Query">The query text.</param>
/// <param name="Intent">What the searcher wants, when the set says.</param>
/// <param name="RequestJson">The request judy sent.</param>
/// <param name="DocId">The document that ranks too low or is missing.</param>
/// <param name="DocGrade">Its judged grade.</param>
/// <param name="DocStatus">Where it ranks, in words, or that it is not returned or not in the index.</param>
/// <param name="DocExplanation">Its explanation tree as printed, when it matches.</param>
/// <param name="AgainstId">The document it is compared with.</param>
/// <param name="AgainstGrade">That document's judged grade.</param>
/// <param name="AgainstStatus">Where that document ranks, in words.</param>
/// <param name="AgainstExplanation">Its explanation tree as printed.</param>
/// <param name="ClauseTable">The clauses that score the two differently, as printed.</param>
/// <param name="Notes">What the explanation does not cover.</param>
/// <param name="IndexInfo">A summary of the index mapping and settings, when available.</param>
/// <param name="ShardNote">The note on clauses whose idf rests on different statistics in the two explanations, measured by judy. Null when they agree.</param>
/// <param name="Evidence">The text of the evidence calls: analyzed query tokens, the document's indexed terms, the Lucene rewrite, query rules and synonyms. For Turbopuffer, its query plan.</param>
/// <param name="Engine">The engine the target runs on, when it is not Elasticsearch: <c>turbopuffer</c>. Null means Elasticsearch.</param>
public sealed record WhyContext(
	string Query,
	string? Intent,
	string? RequestJson,
	string DocId,
	int? DocGrade,
	string DocStatus,
	string? DocExplanation,
	string? AgainstId,
	int? AgainstGrade,
	string? AgainstStatus,
	string? AgainstExplanation,
	string? ClauseTable,
	IReadOnlyList<string> Notes,
	string? IndexInfo,
	string? Evidence = null,
	string? ShardNote = null,
	string? Engine = null
);

/// <summary>Asks an LLM to read two <c>_explain</c> trees and say what causes the gap. Its answer is a hypothesis to check.</summary>
public static class WhyAdvisor
{
	/// <summary>The instructions.</summary>
	public const string SystemPrompt =
		"""
		You are a search relevance engineer. You are given one search query, the request that ran it, and Elasticsearch _explain output for a document the searcher wants (it ranks too low or is missing) and, when there is one, for the document that ranks above it. Relevance grades are human or reviewed: grade 3 is a perfect result, 2 relevant, 1 related, 0 irrelevant.
		Say why the wanted document scores as it does. Cite the clause, field, boost or analyzer that causes the gap, using the names in the explanation and the index mapping. If the document does not match, say which term or field fails to match and the analyzer or field type that explains it, using the analyzed query tokens and the document's indexed terms when they are given. Then propose one small, concrete change to the request or the index, and say what it might hurt.
		When a shard statistics note is given, judy measured it from the two explanations: take it as a fact, and do not guess at corpus sizes. Treat your answer as a hypothesis, not a finding. Say what you cannot see: the other queries in the set, the text of the documents, vector or rank-fusion scores, and anything the notes say the explanation leaves out. Do not invent facts about the index you were not shown. Answer in markdown, in under 400 words.
		""";

	/// <summary>The instructions for a Turbopuffer target: a per-clause BM25 score table and a query plan, in place of an <c>_explain</c> tree.</summary>
	public const string TurbopufferSystemPrompt =
		"""
		You are a search relevance engineer. You are given one search query, the Turbopuffer request that ran it, and for a document the searcher wants (it ranks too low or is missing) and, when there is one, for the document that ranks above it: where each ranks and the BM25 score of each clause of the request. A table lists the clauses that score the two differently. Relevance grades are human or reviewed: grade 3 is a perfect result, 2 relevant, 1 related, 0 irrelevant.
		Say why the wanted document scores as it does. Cite the clause, attribute or weight that causes the gap, using the names in the table and the namespace schema. If the document scores zero or is excluded by a filter, say which attribute fails to match the query terms, or which filter removes it, and what in the schema (tokenizer, stemming, stopwords, language) could explain it. Then propose one small, concrete change to the request or the schema, and say what it might hurt.
		The query plan, when given, shows how Turbopuffer ran the request; it does not explain scores. Treat your answer as a hypothesis, not a finding. Say what you cannot see: the other queries in the set, the text of the documents, vector or fused scores, and anything the notes say the breakdown leaves out. Do not invent facts about the namespace you were not shown. Answer in markdown, in under 400 words.
		""";

	/// <summary>The instructions for the engine of <paramref name="context"/>.</summary>
	public static string SystemPromptFor(WhyContext context) => context.Engine == "turbopuffer" ? TurbopufferSystemPrompt : SystemPrompt;

	/// <summary>Builds the user prompt.</summary>
	public static string BuildPrompt(WhyContext c)
	{
		var sb = new StringBuilder();
		sb.Append("Query: ").AppendLine(c.Query);
		if (c.Intent is not null)
			sb.Append("Intent: ").AppendLine(c.Intent);
		if (c.RequestJson is not null)
			sb.Append("Request sent: ").AppendLine(c.RequestJson);
		sb.AppendLine();
		Section(sb, "Wanted document", c.DocId, c.DocGrade, c.DocStatus, c.DocExplanation);
		if (c.AgainstId is not null)
			Section(sb, "Document ranked above it", c.AgainstId, c.AgainstGrade, c.AgainstStatus ?? "", c.AgainstExplanation);
		if (!string.IsNullOrWhiteSpace(c.ShardNote))
			sb
				.AppendLine()
				.AppendLine("Measured from the two explanations (a fact, not a guess):")
				.AppendLine("```")
				.AppendLine(c.ShardNote.TrimEnd())
				.AppendLine("```");
		if (c.ClauseTable is not null)
			sb.AppendLine().AppendLine("Clauses that score the two differently:").AppendLine("```").Append(c.ClauseTable).AppendLine("```");
		if (c.Notes.Count > 0)
		{
			sb.AppendLine().AppendLine("What the explanation does not cover:");
			foreach (var note in c.Notes)
				sb.Append("- ").AppendLine(note);
		}

		Diagnoser.AppendIndex(sb, c.IndexInfo);
		if (!string.IsNullOrWhiteSpace(c.Evidence))
			sb
				.AppendLine()
				.AppendLine(
					c.Engine == "turbopuffer"
						? "Query plan from Turbopuffer (explain_query):"
						: "Evidence read from the cluster (_analyze, _termvectors, _validate/query, query rules, synonym sets):"
				)
				.AppendLine("```")
				.AppendLine(c.Evidence.TrimEnd())
				.AppendLine("```");
		return sb.ToString();
	}

	private static void Section(StringBuilder sb, string title, string id, int? grade, string status, string? tree)
	{
		sb.Append(title).Append(": ").Append(id);
		if (grade is { } g)
			sb.Append(" (judged grade ").Append(g.ToString(CultureInfo.InvariantCulture)).Append(')');
		sb.Append(". ").AppendLine(status);
		if (tree is not null)
			sb.AppendLine("```").Append(tree).AppendLine("```");
		sb.AppendLine();
	}

	/// <summary>Asks the model.</summary>
	public static Task<string> RunAsync(IChatClient chat, WhyContext context, CancellationToken cancellationToken) =>
		chat.CompleteAsync(SystemPromptFor(context), BuildPrompt(context), cancellationToken);
}
