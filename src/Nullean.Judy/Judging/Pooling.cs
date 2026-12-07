using Nullean.Judy.Running;

namespace Nullean.Judy.Judging;

/// <summary>
/// Pools the results of several targets, as TREC does: what a person or a model rates is the union of every target's top results, so
/// no target is scored only on the pages it happened to find itself.
/// </summary>
public static class Pooling
{
	/// <summary>
	/// Merges runs of the same set into one. Each query gets the documents of every run, taking turns by rank (every run's first, then
	/// every run's second) and keeping a document once. A query that failed in one run keeps the others' results, and fails only when it
	/// failed in all of them.
	/// </summary>
	/// <param name="runs">Runs of one set, one per target.</param>
	public static RunResult Merge(IReadOnlyList<RunResult> runs)
	{
		if (runs.Count == 0)
			throw new ArgumentException("Pooling needs at least one run.", nameof(runs));
		if (runs.Count == 1)
			return runs[0];
		var first = runs[0];
		var merged = first
			.Queries
			.Select((q, i) =>
			{
				var ok = runs.Select(r => r.Queries[i]).Where(r => r.Error is null).ToList();
				if (ok.Count == 0)
					return q;
				List<Hit> hits = [];
				var seen = new HashSet<string>(StringComparer.Ordinal);
				for (var rank = 0; rank < ok.Max(r => r.Hits.Count); rank++)
					foreach (var run in ok.Where(r => rank < r.Hits.Count))
						if (seen.Add(run.Hits[rank].Id))
							hits.Add(run.Hits[rank]);
				return q with { Hits = hits, Error = null, Stale = ok.All(r => r.Stale) };
			})
			.ToList();
		return new RunResult(first.SetName, string.Join("+", runs.Select(r => r.TargetName)), runs.Max(r => r.K), merged);
	}
}
