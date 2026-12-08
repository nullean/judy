using System.Text;

namespace Nullean.Judy.Explain;

/// <summary>Prints an <c>_explain</c> tree as indented lines of <c>value - description</c>.</summary>
public static class ExplainFormatter
{
	/// <summary>The depth shown by default. The root is depth 0.</summary>
	public const int DefaultDepth = 6;

	/// <summary>
	/// Prints the tree. Unless <paramref name="full"/> is set, a BM25 <c>score(...)</c> node shows its parts (boost, idf, tf) on one line instead of
	/// as a subtree, and nodes below <paramref name="maxDepth"/> are replaced by a line that counts them.
	/// </summary>
	/// <param name="root">The tree.</param>
	/// <param name="maxDepth">The deepest level printed; the root is level 0. Ignored when <paramref name="full"/> is set.</param>
	/// <param name="full">Print every node.</param>
	public static string Format(ExplainNode root, int maxDepth = DefaultDepth, bool full = false)
	{
		var sb = new StringBuilder();
		Write(sb, root, 0, maxDepth, full);
		return sb.ToString();
	}

	private static void Write(StringBuilder sb, ExplainNode node, int level, int maxDepth, bool full)
	{
		var indent = new string(' ', level * 2);
		sb.Append(indent).Append(ExplainNode.Number(node.Value)).Append(" - ").AppendLine(Clean(node.Description));
		if (node.Details.Count == 0)
			return;
		if (!full && IsScore(node))
		{
			sb
				.Append(indent)
				.Append("  parts: ")
				.AppendLine(string.Join(", ", node.Details.Select(d => $"{Name(d.Description)} {ExplainNode.Number(d.Value)}")));
			return;
		}

		if (!full && level >= maxDepth)
		{
			sb.Append(indent).Append("  ... ").Append(node.Count - 1).AppendLine(" nested nodes hidden (--depth or --full shows them)");
			return;
		}

		foreach (var child in node.Details)
			Write(sb, child, level + 1, maxDepth, full);
	}

	/// <summary>A BM25 term score: <c>score(freq=...), computed as boost * idf * tf from:</c>.</summary>
	private static bool IsScore(ExplainNode node) => node.Description.StartsWith("score(", StringComparison.Ordinal);

	private static string Name(string description)
	{
		var cut = description.IndexOfAny([',', '\n']);
		return Clean(cut < 0 ? description : description[..cut]);
	}

	private static string Clean(string text) => text.ReplaceLineEndings(" ").Trim();
}
