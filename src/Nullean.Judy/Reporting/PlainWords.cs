using System.Globalization;
using System.Text;
using Nullean.Judy.Comparing;
using Nullean.Judy.Modes;
using Nullean.Judy.Scoring;

namespace Nullean.Judy.Reporting;

/// <summary>
/// Says what a report means in plain words, for people who do not know what nDCG is: what each number is, whether a change is real,
/// and what to look at next. The sentences are added after the numbers and never replace them. Every judgement here is arithmetic on
/// the report (a share, a difference, a p-value) or a rule of thumb that says so; nothing claims more than the numbers show.
/// </summary>
public static class PlainWords
{
	private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

	/// <summary>What a scorecard means.</summary>
	public static IReadOnlyList<string> Scorecard(ResultsData r, IReadOnlyList<GateResult> gates, IReadOnlyList<ResultItem> misses)
	{
		List<string> lines = [];
		var k = r.K;
		var card = r.Scorecard;
		if (r.Scorable == 0)
			return ["No query could be scored, so there is nothing to read yet. Check the failed searches above."];

		if (r.Errors > 0)
			lines.Add(
				$"{r.Errors} of {r.Queries} searches failed and are left out of the numbers. Fix them before you trust a score: the rest may flatter the search."
			);

		var first = card.TryGetValue("success@1", out var s1);
		var third = card.TryGetValue("success@3", out var s3);
		if (first && third)
			lines.Add(
				$"For {Pct(s1)} of queries the first result is relevant (success@1), and {Pct(s3)} have a relevant result in the first three (success@3)."
			);
		else if (first)
			lines.Add($"For {Pct(s1)} of queries the first result is relevant (success@1).");

		if (card.TryGetValue($"ndcg@{k}", out var ndcg))
			lines.Add(
				$"ndcg@{k} is {Fmt(ndcg)}: the top {k} earns {Pct(ndcg)} of what a perfect ordering of the judged documents would (1.0 is perfect). " +
					"Use it to compare against a baseline: what is achievable depends on your data."
			);

		if (card.TryGetValue($"mrr@{k}", out var mrr) && mrr > 0)
			lines.Add($"mrr@{k} is {Fmt(mrr)}: the first relevant result sits at roughly rank {(1 / mrr).ToString("0.#", Inv)}.");

		if (card.TryGetValue($"recall@{k}", out var recall))
			lines.Add(
				$"recall@{k} is {Fmt(recall)}: the top {k} holds {Pct(recall)} of all the documents judged relevant" +
					(recall < 0.3 ? ", which is low when many documents answer each query, however good the ranking." : ".")
			);

		if (card.TryGetValue($"judged@{k}", out var judged))
		{
			var coverage = judged >= 0.9 ? "well covered" : judged >= 0.7 ? "mostly covered" : "poorly covered";
			lines.Add(
				$"{Pct(judged)} of the top {k} results have a judgement ({coverage}). Results nobody judged count as not relevant, so scores are a floor" +
					(judged < 0.8 ? ", and the gap is large enough to matter: 'judy judge' has an LLM label the missing ones." : ".")
			);
		}

		var ranked = misses.Count(m => !m.Stale);
		var stale = misses.Count(m => m.Stale);
		if (ranked > 0 && r.Scorable > 0)
			lines.Add(
				$"{ranked} of {r.Scorable} queries ({Pct((double)ranked / r.Scorable)}) returned nothing relevant in the top {k}. These are the clearest failures: start with the misses listed above."
			);
		if (stale > 0)
			lines.Add(
				$"{stale} queries point at pages that are not in the index, so no search could find them. They still count as misses in every score. Fix or remove those judgements before you read the scores as search quality."
			);

		var spread = WeakGroup(r);
		if (spread is not null)
			lines.Add(spread);

		if (gates.Count > 0)
		{
			var failed = gates.Where(g => !g.Passed).ToList();
			lines.Add(
				failed.Count == 0
					? gates.Count == 1 ? "The gate passed." : $"All {gates.Count} gates passed."
					: $"{failed.Count} of {gates.Count} gate{(gates.Count == 1 ? "" : "s")} failed ({string.Join(", ", failed.Select(g => g.Gate.Metric.Name))}): a CI job would stop here, with exit code 1."
			);
		}

		return lines;
	}

	/// <summary>The family of groups (such as words or mode) with the widest spread on ndcg, when the spread is worth a sentence.</summary>
	private static string? WeakGroup(ResultsData r)
	{
		var key = $"ndcg@{r.K}";
		var candidates = r
			.ByTag
			.Where(t => t.Key.Contains(':', StringComparison.Ordinal) && t.Value.ContainsKey(key))
			.GroupBy(t => t.Key.Split(':')[0])
			.Where(f => f.Count() >= 2)
			.Select(f => (Family: f.Key, Low: f.OrderBy(g => g.Value[key]).First(), High: f.OrderByDescending(g => g.Value[key]).First()))
			.Select(f => (f.Family, f.Low, f.High, Gap: f.High.Value[key] - f.Low.Value[key]))
			.Where(f => f.Gap >= 0.1)
			.OrderByDescending(f => f.Gap)
			.ToList();
		if (candidates.Count == 0)
			return null;
		var (family, low, high, _) = candidates[0];
		return $"By {family}, {low.Key} scores lowest on {key} ({Fmt(low.Value[key])}) and {high.Key} highest ({Fmt(high.Value[key])}): look at {low.Key} first.";
	}

	/// <summary>What a comparison means.</summary>
	public static IReadOnlyList<string> Comparison(Comparison c)
	{
		List<string> lines = [];
		if (c.Paired == 0)
			return ["No query could be compared, so there is no verdict."];
		var delta = c.MeanDelta;
		var relative = c.BaselineMean > 0 ? Math.Abs(delta) / c.BaselineMean : (double?)null;
		var size = relative is { } rel ? $" ({Pct(rel)} {(delta >= 0 ? "more" : "less")} than the baseline's {Fmt(c.BaselineMean)})" : "";

		if (c.PValue is { } p)
		{
			if (p < 0.05)
				lines.Add(
					delta >= 0
						? $"{c.CandidateTarget} is better than {c.BaselineTarget}, and the difference is unlikely to be chance (p = {p.ToString("0.####", Inv)}). On average {c.Metric} goes up by {Fmt(Math.Abs(delta))}{size}."
						: $"{c.CandidateTarget} is worse than {c.BaselineTarget}, and the difference is unlikely to be chance (p = {p.ToString("0.####", Inv)}). On average {c.Metric} goes down by {Fmt(Math.Abs(delta))}{size}."
				);
			else
				lines.Add(
					$"No reliable difference: {c.Metric} moved by {Signed(delta)} on average{size}, but that is within what chance produces on these queries (p = {p.ToString("0.####", Inv)}). " +
						(c.Paired < 30
							? $"With only {c.Paired} queries a real difference could be hidden: add judged queries to be sure."
							: "Treat the two as equal unless you have another reason.")
				);
		}
		else
		{
			lines.Add($"{c.Metric} moved by {Signed(delta)} on average{size}. There are too few paired queries to say whether that is more than chance.");
		}

		var wins = (double)c.Wins / c.Paired;
		var losses = (double)c.Losses / c.Paired;
		lines.Add($"{c.Wins} of {c.Paired} queries improved ({Pct(wins)}), {c.Losses} got worse ({Pct(losses)}) and {c.Ties} did not change.");
		if (delta > 0 && losses >= 0.1)
			lines.Add(
				$"A better average can hide queries that got worse, and here {Pct(losses)} did. Read 'most regressed' before you ship: if those are queries your users care about, the average is not the whole story."
			);
		else if (delta < 0 && wins >= 0.1)
			lines.Add($"Even so, {Pct(wins)} of queries improved. Read 'most improved' to see whether the change helps some kinds of query.");

		return lines;
	}

	/// <summary>What a mode report means.</summary>
	public static IReadOnlyList<string> Modes(ModeReport r)
	{
		List<string> lines = [];
		var best = r.Targets.OrderByDescending(t => t.Mean).First();
		var worst = r.Targets.OrderBy(t => t.Mean).First();
		lines.Add(
			$"On its own, {best.Name} is the best way to search here ({Fmt(best.Mean)} {r.Metric}) and {worst.Name} the weakest ({Fmt(worst.Mean)}). " +
				"A router is the logic that picks lexical, semantic or hybrid for each query; the numbers above say whether one is worth having."
		);
		var headroom = r.Oracle - best.Mean;
		lines.Add(
			$"If every query used whichever way scored best for it (the oracle, {Fmt(r.Oracle)}), the score would be {Signed(headroom)} above always using {best.Name}. " +
				"That is the most any rule for choosing could add."
		);
		if (r.Router is { } router)
		{
			var gain = router.GainOverBestSingle;
			lines.Add(
				gain > 0
					? $"Your router ({router.Name}) scores {Fmt(router.Mean)}, {Fmt(gain)} above always using {best.Name}: routing pays off here."
					: $"Your router ({router.Name}) scores {Fmt(router.Mean)}, {Fmt(Math.Abs(gain))} {(gain == 0 ? "the same as" : "below")} always using {best.Name}: on this data routing does not pay off. " +
						$"Running {best.Name} for every query is simpler and scores {(gain == 0 ? "the same" : "higher")}."
			);
			if (router.RegretVsOracle > 0.01)
				lines.Add($"It leaves {Fmt(router.RegretVsOracle)} of the oracle's potential on the table, so a better rule has room to win.");
		}

		return lines;
	}

	/// <summary>The sentences as a plain-text block, wrapped, to be appended after a report.</summary>
	public static string Text(IReadOnlyList<string> lines)
	{
		if (lines.Count == 0)
			return "";
		var sb = new StringBuilder("\nin plain words\n");
		foreach (var line in lines)
			Wrap(sb, line, "  ", 100);
		return sb.ToString();
	}

	/// <summary>The sentences as a Markdown block.</summary>
	public static string Markdown(IReadOnlyList<string> lines) =>
		lines.Count == 0 ? "" : "\n**In plain words**\n\n" + string.Concat(lines.Select(l => "- " + l + "\n"));

	private static void Wrap(StringBuilder sb, string text, string indent, int width)
	{
		sb.Append(indent);
		var column = indent.Length;
		var first = true;
		foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
		{
			if (!first && column + 1 + word.Length > width)
			{
				sb.Append('\n').Append(indent).Append("  ");
				column = indent.Length + 2;
				first = true;
			}

			if (!first)
			{
				sb.Append(' ');
				column++;
			}

			sb.Append(word);
			column += word.Length;
			first = false;
		}

		sb.Append('\n');
	}

	private static string Fmt(double v) => v.ToString("0.000", Inv);

	private static string Signed(double v) => (v >= 0 ? "+" : "-") + Math.Abs(v).ToString("0.000", Inv);

	private static string Pct(double v) => (v * 100).ToString("0", Inv) + "%";
}
