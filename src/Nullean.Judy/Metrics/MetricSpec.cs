using System.Globalization;

namespace Nullean.Judy.Metrics;

/// <summary>The ranking metrics judy computes.</summary>
public enum MetricKind
{
	/// <summary>1 when any relevant document is in the top k, else 0.</summary>
	Success,

	/// <summary>The share of the top k that is relevant.</summary>
	Precision,

	/// <summary>The share of all relevant documents that is in the top k.</summary>
	Recall,

	/// <summary>The reciprocal rank of the first relevant document, within k.</summary>
	Mrr,

	/// <summary>Normalised discounted cumulative gain with exponential gain.</summary>
	Ndcg,

	/// <summary>Expected reciprocal rank (Chapelle et al., 2009).</summary>
	Err,

	/// <summary>The share of the top k that carries any judgement.</summary>
	Judged,
}

/// <summary>A metric at a cut-off, written <c>ndcg@10</c>.</summary>
public readonly record struct MetricSpec(MetricKind Kind, int K)
{
	/// <summary>The canonical name, such as <c>ndcg@10</c>.</summary>
	public string Name => $"{KindName(Kind)}@{K.ToString(CultureInfo.InvariantCulture)}";

	/// <summary>The default set: Success@1, Success@3, MRR, nDCG, Recall and ERR at <paramref name="k"/>, and Judged@k.</summary>
	public static IReadOnlyList<MetricSpec> Defaults(int k)
	{
		List<MetricSpec> list = [new(MetricKind.Success, 1)];
		if (k >= 3)
			list.Add(new(MetricKind.Success, 3));
		list.Add(new(MetricKind.Mrr, k));
		list.Add(new(MetricKind.Ndcg, k));
		list.Add(new(MetricKind.Recall, k));
		list.Add(new(MetricKind.Err, k));
		list.Add(new(MetricKind.Judged, k));
		return list;
	}

	/// <summary>Parses <c>kind@k</c>, such as <c>ndcg@10</c>. Names are case-insensitive.</summary>
	/// <exception cref="FormatException">The text is not a known metric with a positive cut-off.</exception>
	public static MetricSpec Parse(string text)
	{
		ArgumentNullException.ThrowIfNull(text);
		if (!TryParse(text, out var spec))
		{
			throw new FormatException(
				$"'{text}' is not a metric. Write it as kind@k, with kind one of success, precision, recall, mrr, ndcg, err or judged, for example ndcg@10."
			);
		}

		return spec;
	}

	/// <summary>Parses <c>kind@k</c>.</summary>
	public static bool TryParse(string text, out MetricSpec spec)
	{
		spec = default;
		var at = text.IndexOf('@', StringComparison.Ordinal);
		if (at <= 0 || !int.TryParse(text.AsSpan(at + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var k) || k < 1)
			return false;
		MetricKind? kind = text[..at].ToLowerInvariant() switch
		{
			"success" => MetricKind.Success,
			"precision" or "p" => MetricKind.Precision,
			"recall" => MetricKind.Recall,
			"mrr" => MetricKind.Mrr,
			"ndcg" => MetricKind.Ndcg,
			"err" => MetricKind.Err,
			"judged" => MetricKind.Judged,
			_ => null,
		};
		if (kind is null)
			return false;
		spec = new MetricSpec(kind.Value, k);
		return true;
	}

	private static string KindName(MetricKind kind) => kind switch
	{
		MetricKind.Success => "success",
		MetricKind.Precision => "precision",
		MetricKind.Recall => "recall",
		MetricKind.Mrr => "mrr",
		MetricKind.Ndcg => "ndcg",
		MetricKind.Err => "err",
		_ => "judged",
	};
}
