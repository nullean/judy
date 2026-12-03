namespace Nullean.Judy.Scoring;

/// <summary>A query whose first relevant document came too late, or not at all.</summary>
/// <param name="Id">The query id.</param>
/// <param name="Q">The query text.</param>
/// <param name="RequiredRank">The rank the first relevant document had to reach.</param>
/// <param name="FoundRank">The rank of the first relevant document, or null when no relevant document came back.</param>
public sealed record RankMiss(string Id, string Q, int RequiredRank, int? FoundRank);

/// <summary>
/// The per-query rank check of a run. A query with a required rank misses when its first relevant document ranks beyond that rank or is
/// absent. A query whose search failed is an error, not a miss, so it counts in neither <see cref="Checked"/> nor <see cref="Misses"/>.
/// </summary>
/// <param name="Checked">How many queries had a required rank and a search that succeeded.</param>
/// <param name="Misses">The queries that missed, in set order.</param>
/// <param name="Errors">How many queries had a required rank but a failed search.</param>
/// <param name="Unjudged">How many queries had a required rank but nothing judged relevant. They are not checked, because no rank can be right.</param>
public sealed record RequiredRankResult(int Checked, IReadOnlyList<RankMiss> Misses, int Errors, int Unjudged = 0)
{
	/// <summary>True when no query missed.</summary>
	public bool Passed => Misses.Count == 0;

	/// <summary>Checks each query of a run against its required rank. This is a pure function of the items.</summary>
	public static RequiredRankResult Evaluate(IEnumerable<ResultItem> items)
	{
		var checkedCount = 0;
		var errors = 0;
		var unjudged = 0;
		List<RankMiss> misses = [];
		foreach (var item in items)
		{
			if (item.RequiredRank is not { } required)
				continue;
			if (item.Error is not null)
			{
				errors++;
				continue;
			}

			if (item.Unjudged)
			{
				unjudged++;
				continue;
			}

			checkedCount++;
			if (item.FirstRelevantRank is not { } found || found > required)
				misses.Add(new RankMiss(item.Id, item.Q, required, item.FirstRelevantRank));
		}

		return new RequiredRankResult(checkedCount, misses, errors, unjudged);
	}
}
