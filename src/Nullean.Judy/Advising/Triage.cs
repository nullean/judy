using Nullean.Judy.Model;
using Nullean.Judy.Scoring;

namespace Nullean.Judy.Advising;

/// <summary>Why a query does not have a relevant document first. Each bucket has one next action.</summary>
public enum MissKind
{
	/// <summary>Every relevant document of the query is missing from the index. No search can find it: fix the set or the content.</summary>
	Stale,

	/// <summary>An LLM label nobody has reviewed marks a relevant document that ranks above the first trusted one. Reviewing decides it.</summary>
	Pending,

	/// <summary>Documents nobody judged rank above the first relevant one, so the miss may be a false one. Judging decides it.</summary>
	UnjudgedAbove,

	/// <summary>No relevant document is in the returned top k: a matching problem.</summary>
	NotRetrieved,

	/// <summary>A relevant document is returned but not first: a ranking problem.</summary>
	RankedLow,
}

/// <summary>One query that is not answered first, and what judy knows about it.</summary>
/// <param name="Id">The query id.</param>
/// <param name="Q">The query text.</param>
/// <param name="Kind">The bucket.</param>
/// <param name="FirstTrustedRank">The rank of the first relevant document that a human or an approved label rated, or null.</param>
/// <param name="Unjudged">How many returned documents nobody judged rank above that document (all of them, when it is null).</param>
/// <param name="Pending">How many unreviewed LLM labels mark a relevant document above it.</param>
public sealed record TriagedQuery(string Id, string Q, MissKind Kind, int? FirstTrustedRank, int Unjudged, int Pending);

/// <summary>The misses of one run, sorted into the buckets.</summary>
/// <param name="Scorable">How many queries have something relevant known. Only these can miss.</param>
/// <param name="Answered">How many of them have a trusted relevant document first.</param>
/// <param name="Misses">The queries that do not, in set order.</param>
/// <param name="Errors">How many searches failed. They are in no bucket.</param>
/// <param name="UnjudgedHits">How many returned documents in the top k are unjudged, over all queries.</param>
/// <param name="ReturnedHits">How many documents were returned in the top k, over all queries.</param>
public sealed record TriageResult(int Scorable, int Answered, IReadOnlyList<TriagedQuery> Misses, int Errors, int UnjudgedHits, int ReturnedHits)
{
	/// <summary>The misses in one bucket.</summary>
	public IReadOnlyList<TriagedQuery> In(MissKind kind) => [.. Misses.Where(m => m.Kind == kind)];

	/// <summary>The share of returned top-k documents nobody judged, between 0 and 1.</summary>
	public double UnjudgedShare => ReturnedHits == 0 ? 0 : (double)UnjudgedHits / ReturnedHits;
}

/// <summary>
/// Sorts the queries that do not have a relevant document first into buckets, from what a run already knows. It sends nothing, so
/// it is free to run before anything that costs a model call.
/// </summary>
public static class Triage
{
	/// <summary>Classifies every scorable query of <paramref name="card"/>.</summary>
	/// <param name="card">A run scored with unreviewed LLM labels included, so a pending label shows as <c>~grade id</c>.</param>
	/// <param name="set">The judgement set, for its threshold and depth.</param>
	public static TriageResult Classify(Scorecard card, JudgementSet set)
	{
		List<TriagedQuery> misses = [];
		var scorable = 0;
		var answered = 0;
		var unjudgedHits = 0;
		var returned = 0;
		foreach (var query in card.Queries)
		{
			if (query.Run.Error is not null)
				continue;
			var marks = query.Marks.Take(set.K).Select(Mark.Parse).ToList();
			returned += marks.Count;
			unjudgedHits += marks.Count(m => m.Kind == MarkKind.Unjudged);
			if (!query.Scorable)
				continue;
			scorable++;

			var firstTrusted = marks.FindIndex(m => m.Kind == MarkKind.Trusted && m.Grade >= set.Threshold);
			if (firstTrusted == 0)
			{
				answered++;
				continue;
			}

			List<Mark> above = firstTrusted < 0 ? marks : [.. marks.Take(firstTrusted)];
			var unjudged = above.Count(m => m.Kind == MarkKind.Unjudged);
			var pending = above.Count(m => m.Kind == MarkKind.Pending && m.Grade >= set.Threshold);
			var kind = query.Run.Stale
				? MissKind.Stale
				: pending > 0 ? MissKind.Pending : unjudged > 0 ? MissKind.UnjudgedAbove : firstTrusted < 0 ? MissKind.NotRetrieved : MissKind.RankedLow;
			misses.Add(new TriagedQuery(query.Run.Query.Id, query.Run.Query.Q, kind, firstTrusted < 0 ? null : firstTrusted + 1, unjudged, pending));
		}

		return new TriageResult(scorable, answered, misses, card.Errors, unjudgedHits, returned);
	}

	/// <summary>What a mark says about a returned document.</summary>
	internal enum MarkKind
	{
		/// <summary>Rated by a person or an approved label.</summary>
		Trusted,

		/// <summary>Graded by an LLM, not reviewed.</summary>
		Pending,

		/// <summary>Nobody judged it.</summary>
		Unjudged,
	}

	internal readonly record struct Mark(MarkKind Kind, int Grade)
	{
		/// <summary>Reads <c>grade id</c>, <c>~grade id</c> or <c>? id</c>, the forms a scorecard writes.</summary>
		public static Mark Parse(string mark)
		{
			if (mark.StartsWith('?'))
				return new Mark(MarkKind.Unjudged, 0);
			var pending = mark.StartsWith('~');
			var text = (pending ? mark[1..] : mark).Split(' ', 2)[0];
			var grade = int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var g) ? g : 0;
			return new Mark(pending ? MarkKind.Pending : MarkKind.Trusted, grade);
		}
	}
}
