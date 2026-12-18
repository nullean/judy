using System.Globalization;
using System.Text;
using Nullean.Judy.Running;

namespace Nullean.Judy.Explain;

/// <summary>Prints a <see cref="ScoreBreakdown"/> as a table, in the shape of the clause table <c>judy why</c> prints for Elasticsearch.</summary>
public static class BreakdownFormatter
{
	/// <summary>
	/// One line for each clause that scores the two documents differently, then the total: the wanted document, the document it is compared with,
	/// and the second minus the first. A clause both score the same is left out, and the last line says how many.
	/// </summary>
	public static string Table(ScoreBreakdown breakdown, BreakdownDoc doc, BreakdownDoc against, string docLabel = "doc", string againstLabel = "against")
	{
		List<(string Name, double? Doc, double? Against)> rows = [];
		var same = 0;
		for (var i = 0; i < breakdown.Clauses.Count; i++)
		{
			var d = i < doc.Clauses.Count ? doc.Clauses[i] : null;
			var a = i < against.Clauses.Count ? against.Clauses[i] : null;
			if (Math.Abs((d ?? 0) - (a ?? 0)) < 1e-9)
				same++;
			else
				rows.Add((breakdown.Clauses[i], d, a));
		}

		rows = [.. rows.OrderByDescending(r => Math.Abs((r.Against ?? 0) - (r.Doc ?? 0)))];
		var width = Math.Max(rows.Count == 0 ? 0 : rows.Max(r => r.Name.Length), "clause".Length);
		var sb = new StringBuilder();
		sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{"clause".PadRight(width)}  {docLabel,10}  {againstLabel,10}  {"gap",10}"));
		foreach (var (name, d, a) in rows)
			sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{name.PadRight(width)}  {Number(d),10}  {Number(a),10}  {Gap(d, a),10}"));
		if (doc.Total is not null || against.Total is not null)
			sb.AppendLine(
				string.Create(
					CultureInfo.InvariantCulture,
					$"{"total".PadRight(width)}  {Number(doc.Total),10}  {Number(against.Total),10}  {Gap(doc.Total, against.Total),10}"
				)
			);
		if (same > 0)
			sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"({same} clause{(same == 1 ? "" : "s")} score the two the same)"));
		return sb.ToString();
	}

	private static string Number(double? value) => value is null ? "-" : value.Value.ToString("0.####", CultureInfo.InvariantCulture);

	private static string Gap(double? doc, double? against) =>
		doc is null && against is null ? "-" : ((against ?? 0) - (doc ?? 0)).ToString("+0.####;-0.####;0", CultureInfo.InvariantCulture);
}
