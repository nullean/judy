using System.Text;
using System.Text.RegularExpressions;

namespace Nullean.Judy.Explain;

/// <summary>How much one clause adds to each of two documents.</summary>
/// <param name="Clause">The clause, such as <c>title:shoes</c>.</param>
/// <param name="Doc">Its contribution to the document, or null when the clause did not score it.</param>
/// <param name="Against">Its contribution to the document it is compared with, or null when it did not score that one.</param>
public sealed record ClauseDelta(string Clause, double? Doc, double? Against)
{
	/// <summary>What the other document gains over the first one from this clause: positive means the other document leads.</summary>
	public double Delta => (Against ?? 0) - (Doc ?? 0);
}

/// <summary>The clause-by-clause difference between the explanations of two documents.</summary>
public static partial class ClauseDiff
{
	/// <summary>
	/// The score each clause adds, by clause. A <c>weight(field:term in N)</c> node is one clause, summed over repeats. A <c>max of:</c> node counts only
	/// its largest branch, as Elasticsearch scores it. Other nodes are walked through.
	/// </summary>
	public static IReadOnlyDictionary<string, double> Contributions(ExplainNode root)
	{
		var map = new Dictionary<string, double>(StringComparer.Ordinal);
		Collect(root, (key, node, _) => map[key] = map.GetValueOrDefault(key) + node.Value);
		return map;
	}

	/// <summary>The <c>weight(field:term in N)</c> node of each term clause, by the same clause names as <see cref="Contributions"/>. A repeated clause keeps its first node.</summary>
	public static IReadOnlyDictionary<string, ExplainNode> WeightNodes(ExplainNode root)
	{
		var map = new Dictionary<string, ExplainNode>(StringComparer.Ordinal);
		Collect(root, (key, node, isWeight) =>
		{
			if (isWeight)
				map.TryAdd(key, node);
		});
		return map;
	}

	private static void Collect(ExplainNode node, Action<string, ExplainNode, bool> visit)
	{
		var weight = Weight().Match(node.Description);
		if (weight.Success)
		{
			visit(weight.Groups[1].Value, node, true);
			return;
		}

		if (node.Details.Count == 0)
		{
			// a leaf that is not a term weight, such as a constant score or a function boost; zero leaves ("no matching term") add nothing
			if (Math.Abs(node.Value) > 0)
				visit(node.Description.ReplaceLineEndings(" ").Trim(), node, false);
			return;
		}

		if (node.Description.StartsWith("max of:", StringComparison.Ordinal))
		{
			var best = node.Details.MaxBy(d => d.Value);
			if (best is not null)
				Collect(best, visit);
			return;
		}

		foreach (var child in node.Details)
			Collect(child, visit);
	}

	/// <summary>Compares two documents. The clauses that differ come first, by the size of the difference, and at most <paramref name="max"/> are returned.</summary>
	public static IReadOnlyList<ClauseDelta> Compare(ExplainNode doc, ExplainNode against, int max = 8)
	{
		var a = Contributions(doc);
		var b = Contributions(against);
		return [
			.. a
				.Keys
				.Union(b.Keys, StringComparer.Ordinal)
				.Select(k => new ClauseDelta(k, a.TryGetValue(k, out var x) ? x : null, b.TryGetValue(k, out var y) ? y : null))
				.Where(c => Math.Abs(c.Delta) > 1e-9)
				.OrderByDescending(c => Math.Abs(c.Delta))
				.ThenBy(c => c.Clause, StringComparer.Ordinal)
				.Take(max)
		];
	}

	/// <summary>Prints the comparison as a table, with the totals first.</summary>
	/// <param name="deltas">The result of <see cref="Compare"/>.</param>
	/// <param name="docLabel">The heading for the first document.</param>
	/// <param name="againstLabel">The heading for the document it is compared with.</param>
	/// <param name="docTotal">The first document's score.</param>
	/// <param name="againstTotal">The other document's score.</param>
	public static string Format(IReadOnlyList<ClauseDelta> deltas, string docLabel, string againstLabel, double docTotal, double againstTotal)
	{
		var sb = new StringBuilder();
		sb
			.Append("score: ")
			.Append(docLabel)
			.Append(' ')
			.Append(ExplainNode.Number(docTotal))
			.Append(", ")
			.Append(againstLabel)
			.Append(' ')
			.Append(ExplainNode.Number(againstTotal))
			.Append(", gap ")
			.AppendLine((againstTotal - docTotal).ToString("+0.0000;-0.0000;0.0000", System.Globalization.CultureInfo.InvariantCulture));
		if (deltas.Count == 0)
		{
			sb.AppendLine("no clause scores the two documents differently");
			return sb.ToString();
		}

		var width = Math.Min(48, deltas.Max(d => d.Clause.Length));
		sb.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"{"clause".PadRight(width)}  {docLabel,10}  {againstLabel,10}  {"gap",9}");
		foreach (var d in deltas)
		{
			var name = d.Clause.Length > width ? d.Clause[..(width - 3)] + "..." : d.Clause;
			sb.AppendLine(
				System.Globalization.CultureInfo.InvariantCulture,
				$"{name.PadRight(width)}  {Cell(d.Doc),10}  {Cell(d.Against),10}  {d.Delta.ToString("+0.0000;-0.0000;0.0000", System.Globalization.CultureInfo.InvariantCulture),9}"
			);
		}

		return sb.ToString();
	}

	private static string Cell(double? value) => value is null ? "-" : ExplainNode.Number(value.Value);

	// weight(title:shoes in 4) [PerFieldSimilarity], result of:   or   weight(title:shoes^2.0 in 4) [...]
	[GeneratedRegex(@"^weight\((.+?) in \d+\)")]
	private static partial Regex Weight();
}
