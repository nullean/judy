using Nullean.Judy.Model;
using Nullean.Judy.Running;

namespace Nullean.Judy.Explain;

/// <summary>A returned document with its rank.</summary>
/// <param name="Rank">The position, from 1.</param>
/// <param name="Id">The normalised id, as the judgements spell it.</param>
/// <param name="RawId">The id as the index returned it.</param>
/// <param name="Score">The engine's score.</param>
/// <param name="Title">The title, when the target gives one.</param>
public sealed record RankedHit(int Rank, string Id, string RawId, double? Score, string? Title);

/// <summary>The pure decisions behind <c>judy why</c>: where a document ranks, and which one to ask about.</summary>
public static class WhyPlan
{
	/// <summary>Ranks the hits: ids are normalised and a document counts at its first position only, as in a run.</summary>
	public static IReadOnlyList<RankedHit> Rank(IReadOnlyList<Hit> hits, IdNormalizer normalizer, int k)
	{
		HashSet<string> seen = [with(StringComparer.Ordinal)];
		List<RankedHit> ranked = [];
		foreach (var hit in hits)
		{
			var id = normalizer.Normalize(hit.Id);
			if (!seen.Add(id))
				continue;
			ranked.Add(new RankedHit(ranked.Count + 1, id, hit.Id, hit.Score, hit.Title));
			if (ranked.Count == k)
				break;
		}

		return ranked;
	}

	/// <summary>The rank of a document in the ranked hits, or null when it is not there.</summary>
	public static RankedHit? Find(IReadOnlyList<RankedHit> ranked, string id, IdNormalizer normalizer)
	{
		var wanted = normalizer.Normalize(id);
		return ranked.FirstOrDefault(h => h.Id == wanted);
	}

	/// <summary>The grade a query gives a document, or null when the document is not judged for the query.</summary>
	public static int? GradeOf(JudgedQuery query, string id, IdNormalizer normalizer)
	{
		var wanted = normalizer.Normalize(id);
		int? best = null;
		foreach (var (key, grade) in query.Ratings)
		{
			if (normalizer.Normalize(key) == wanted && (best is null || grade > best))
				best = grade;
		}

		return best;
	}

	/// <summary>
	/// The document to ask about when the user names none: the best-graded relevant document that is not at rank 1. Among equal grades, a
	/// document that was returned comes before one that was not, higher ranks first.
	/// </summary>
	/// <returns>The judged id, or null when no relevant document is left.</returns>
	public static string? PickDoc(JudgedQuery query, IReadOnlyList<RankedHit> ranked, int threshold, IdNormalizer normalizer)
	{
		var top = ranked.Count > 0 ? ranked[0].Id : null;
		return query
			.Ratings
			.Where(r => r.Value >= threshold && normalizer.Normalize(r.Key) != top)
			.OrderByDescending(r => r.Value)
			.ThenBy(r => Find(ranked, r.Key, normalizer)?.Rank ?? int.MaxValue)
			.ThenBy(r => r.Key, StringComparer.Ordinal)
			.Select(r => r.Key)
			.FirstOrDefault();
	}
}
