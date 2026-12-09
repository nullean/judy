using System.Text;
using Nullean.Judy.Judging;

namespace Nullean.Judy.Advising;

/// <summary>What the advisor is told about a run.</summary>
/// <param name="SetName">The judgement set.</param>
/// <param name="TargetName">The target.</param>
/// <param name="Kind">dsl, esql, builder, tpuf, http or run.</param>
/// <param name="Template">The query template or text, when judy has it.</param>
/// <param name="Metric">The metric the failures are ranked by.</param>
/// <param name="Mean">The mean of that metric over the set.</param>
/// <param name="Failures">The worst queries.</param>
/// <param name="IndexInfo">A summary of the index mapping and settings, when the target can describe its index.</param>
public sealed record DiagnoseContext(
	string SetName,
	string TargetName,
	string Kind,
	string? Template,
	string Metric,
	double Mean,
	IReadOnlyList<FailedQuery> Failures,
	string? IndexInfo = null
);

/// <summary>
/// Asks an LLM why queries rank their relevant documents badly. Unlike the judge, the advisor does see the search request:
/// the question is about how the engine read the query, not about whether a document is relevant.
/// </summary>
public static class Diagnoser
{
	/// <summary>The instructions.</summary>
	public const string SystemPrompt =
		"""
		You are a search relevance engineer. You are given a search request template, queries that rank their relevant documents badly, what the engine returned, and which judged-relevant documents it did not return in the top results. The relevance labels are human or reviewed judgements: grade 3 is a perfect result, 2 relevant, 1 related, 0 irrelevant, ? unjudged.
		For each query say, briefly and concretely, why the relevant documents rank where they do, citing the field, boost, analyzer or clause in the request that causes it. Then say what pattern the queries share, and propose a small number of specific changes to the request, each with the queries it should help and any it might hurt. When the index mapping and settings are given, use them: say which analyzer or field type explains a ranking, and which field the request ignores. Do not invent facts about the index you were not shown; say what you would need to check. Answer in markdown.
		""";

	/// <summary>Builds the user prompt.</summary>
	public static string BuildPrompt(DiagnoseContext context)
	{
		var sb = new StringBuilder();
		sb.Append("Set: ").Append(context.SetName).Append(", target: ").Append(context.TargetName).Append(" (").Append(context.Kind).AppendLine(")");
		sb.Append("Mean ").Append(context.Metric).Append(": ").AppendLine(context.Mean.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
		if (context.Template is not null)
		{
			sb
				.AppendLine()
				.AppendLine("Request template ({{query}} and {{size}} are filled in per query):")
				.AppendLine("```")
				.AppendLine(context.Template)
				.AppendLine("```");
		}

		AppendIndex(sb, context.IndexInfo);
		AppendFailures(sb, context.Failures);
		return sb.ToString();
	}

	/// <summary>Writes the index mapping and settings, when judy has them.</summary>
	public static void AppendIndex(StringBuilder sb, string? indexInfo)
	{
		if (string.IsNullOrWhiteSpace(indexInfo))
			return;
		sb
			.AppendLine()
			.AppendLine("Index mapping and settings (read from the cluster; fields show their type and analysis):")
			.AppendLine("```")
			.AppendLine(indexInfo)
			.AppendLine("```");
	}

	/// <summary>Writes the failing queries: the request, what came back and what is missing.</summary>
	public static void AppendFailures(StringBuilder sb, IReadOnlyList<FailedQuery> failures)
	{
		foreach (var f in failures)
		{
			sb.AppendLine().Append("## Query ").Append(f.Id).Append(": ").AppendLine(f.Q);
			if (f.Intent is not null)
				sb.Append("Intent: ").AppendLine(f.Intent);
			sb
				.Append("Score ")
				.Append(f.Score.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture))
				.Append("; first relevant at rank ")
				.AppendLine(f.FirstRelevantRank?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none");
			if (f.RequestJson is not null)
				sb.Append("Request sent: ").AppendLine(f.RequestJson);
			sb.AppendLine("Returned:");
			foreach (var h in f.Hits)
			{
				sb.Append("  ").Append(h.Rank).Append(". [").Append(h.Mark.Split(' ')[0]).Append("] ").Append(h.Id);
				if (h.Title is not null)
					sb.Append(" - ").Append(h.Title);
				sb.AppendLine();
				if (h.Snippet is not null)
					sb.Append("       ").AppendLine(h.Snippet);
			}

			if (f.Missing.Count > 0)
			{
				sb.AppendLine("Relevant but not returned:");
				foreach (var m in f.Missing)
				{
					sb.Append("  [").Append(m.Grade).Append("] ").Append(m.Id);
					if (m.Title is not null)
						sb.Append(" - ").Append(m.Title);
					if (m.InIndex == false)
						sb.Append(" (not found in the index: the id may be wrong or the document missing)");
					sb.AppendLine();
					if (m.Snippet is not null)
						sb.Append("       ").AppendLine(m.Snippet);
				}
				if (f.MissingOmitted > 0)
					sb.Append("  ... and ").Append(f.MissingOmitted).AppendLine(" more relevant documents of lower or equal grade, not listed");
			}
		}
	}

	/// <summary>Asks the model.</summary>
	public static Task<string> RunAsync(IChatClient chat, DiagnoseContext context, CancellationToken cancellationToken) =>
		chat.CompleteAsync(SystemPromptFor(context.Kind), BuildPrompt(context), cancellationToken);

	/// <summary>The instructions for a target kind. A Turbopuffer request has a <c>rank_by</c> expression where an Elasticsearch one has clauses and analyzers.</summary>
	public static string SystemPromptFor(string kind) =>
		kind == "tpuf"
			? SystemPrompt +
				"\nThe target is Turbopuffer. Its request has a rank_by expression (BM25 clauses combined with Sum, Max and Product weights, ANN over an embedded attribute, or several queries fused with RRF) and separate filters. Cite the clause, weight, attribute or schema setting (full_text_search, stemming, language, embed) that explains a ranking, not an analyzer or a boost."
			: SystemPrompt;
}
