using System.Globalization;
using System.Text;

namespace Nullean.Judy.Explain;

/// <summary>The BM25 statistics behind the idf of one clause, in one explanation.</summary>
/// <param name="N">The documents that have the field.</param>
/// <param name="DocsWithTerm">The documents that contain the term (<c>n</c> in the formula).</param>
/// <param name="Idf">The idf.</param>
/// <param name="Clause">The value of the whole clause.</param>
/// <param name="Exact">True when the clause is <c>boost * idf * tf</c>, so its value scales with the idf.</param>
public sealed record IdfStats(double N, double DocsWithTerm, double Idf, double Clause, bool Exact);

/// <summary>
/// Finds clauses whose idf rests on different corpus statistics in the explanations of two documents. Elasticsearch computes BM25 statistics
/// per shard, so two documents on different shards are scored against different corpora. These are pure functions of the two trees.
/// </summary>
public static class ShardStats
{
	/// <summary>Reads the idf statistics of a <c>weight(...)</c> node; null when the node has no BM25 idf with an N and an n.</summary>
	public static IdfStats? Read(ExplainNode weight)
	{
		var score = Find(weight, n => n.Description.StartsWith("score(", StringComparison.Ordinal));
		var idf = Find(weight, n => n.Description.StartsWith("idf,", StringComparison.Ordinal));
		var total = idf?.Details.FirstOrDefault(d => d.Description.StartsWith("N,", StringComparison.Ordinal));
		var withTerm = idf?.Details.FirstOrDefault(d => d.Description.StartsWith("n,", StringComparison.Ordinal));
		if (idf is null || total is null || withTerm is null)
			return null;
		var exact = score is not null && score.Description.Contains("computed as boost * idf * tf", StringComparison.Ordinal);
		return new IdfStats(total.Value, withTerm.Value, idf.Value, weight.Value, exact);
	}

	private static ExplainNode? Find(ExplainNode node, Func<ExplainNode, bool> match)
	{
		if (match(node))
			return node;
		foreach (var child in node.Details)
		{
			if (Find(child, match) is { } found)
				return found;
		}

		return null;
	}

	/// <summary>The sentence that follows the numbers.</summary>
	public const string Explanation =
		"BM25 computes the idf per shard, so the two documents were probably scored on different shards, and part of the gap comes from where each document lives, not from the query. A search with search_type=dfs_query_then_fetch scores both on global statistics.";

	/// <summary>
	/// A note for the clauses that both documents score, where N or n differ. Null when every shared clause rests on the same statistics, or
	/// when no clause carries BM25 statistics in both trees.
	/// </summary>
	/// <param name="doc">The explanation of the wanted document.</param>
	/// <param name="against">The explanation of the document it is compared with.</param>
	/// <param name="max">The most clauses listed.</param>
	public static string? Note(ExplainNode doc, ExplainNode against, int max = 6)
	{
		var a = ClauseDiff.WeightNodes(doc);
		var b = ClauseDiff.WeightNodes(against);
		var sb = new StringBuilder();
		var shown = 0;
		var differing = 0;
		foreach (var (clause, docNode) in a)
		{
			if (!b.TryGetValue(clause, out var againstNode) || Read(docNode) is not { } d || Read(againstNode) is not { } g)
				continue;
			if (d.N == g.N && d.DocsWithTerm == g.DocsWithTerm)
				continue;
			differing++;
			if (shown == 0)
				sb.AppendLine("Shard statistics differ between the two documents:");
			if (shown >= max)
				continue;
			shown++;
			sb
				.Append("  ")
				.Append(clause)
				.Append(": doc N ")
				.Append(Count(d.N))
				.Append(", n ")
				.Append(Count(d.DocsWithTerm))
				.Append(", idf ")
				.Append(ExplainNode.Number(d.Idf))
				.Append("; against N ")
				.Append(Count(g.N))
				.Append(", n ")
				.Append(Count(g.DocsWithTerm))
				.Append(", idf ")
				.Append(ExplainNode.Number(g.Idf));
			if (d.Exact && g.Exact && g.Idf > 0)
			{
				// the clause is boost * idf * tf, so the against clause with the doc's idf is clause * (doc idf / against idf)
				var share = g.Clause * (1 - (d.Idf / g.Idf));
				var clauseGap = g.Clause - d.Clause;
				sb.Append("; the idf alone gives against ").Append(Signed(share)).Append(" of this clause's ").Append(Signed(clauseGap)).Append(" gap");
			}

			sb.AppendLine();
		}

		if (differing == 0)
			return null;
		if (differing > shown)
			sb.Append("  ... and ").Append(differing - shown).AppendLine(" more clauses");
		sb.AppendLine(Explanation);
		return sb.ToString();
	}

	private static string Count(double value) => value.ToString("0", CultureInfo.InvariantCulture);

	private static string Signed(double value) => value.ToString("+0.0000;-0.0000;0.0000", CultureInfo.InvariantCulture);
}
