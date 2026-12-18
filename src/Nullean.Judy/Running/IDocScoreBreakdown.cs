namespace Nullean.Judy.Running;

/// <summary>What a target says about one document in a score breakdown.</summary>
/// <param name="DocId">The id judy asked about, as the index holds it.</param>
/// <param name="InIndex">Whether a document with that id exists.</param>
/// <param name="PassesFilters">Whether the document passes the filters of the request. True when the request has none.</param>
/// <param name="Total">The score of the whole ranking expression, or null when the target cannot compute it.</param>
/// <param name="Clauses">The score of each clause, in the order of <see cref="ScoreBreakdown.Clauses"/>; null where the clause has none.</param>
public sealed record BreakdownDoc(string DocId, bool InIndex, bool PassesFilters, double? Total, IReadOnlyList<double?> Clauses);

/// <summary>The score of some documents, clause by clause, and how the engine ran the query.</summary>
/// <param name="Clauses">A label for each scoring clause of the request, such as <c>title BM25</c>.</param>
/// <param name="Docs">One entry for each document asked about, in the order asked.</param>
/// <param name="Plan">The engine's own description of the query plan, or null when it gave none.</param>
/// <param name="Notes">What the breakdown does not cover, and calls that failed.</param>
public sealed record ScoreBreakdown(IReadOnlyList<string> Clauses, IReadOnlyList<BreakdownDoc> Docs, string? Plan, IReadOnlyList<string> Notes);

/// <summary>
/// A target that can score documents clause by clause, for an engine with no explain tree. <c>judy why</c> prints the clauses that
/// score two documents differently, and the query plan when the engine gives one.
/// </summary>
public interface IDocScoreBreakdown
{
	/// <summary>Scores the documents for each clause of the request. A call the engine refuses becomes a note; this method does not throw for it.</summary>
	/// <param name="requestJson">The request the target ran, as <see cref="SearchOutcome.RequestJson"/> holds it.</param>
	/// <param name="docIds">The ids as the index holds them.</param>
	/// <param name="cancellationToken">Cancels the calls.</param>
	Task<ScoreBreakdown> BreakdownAsync(string requestJson, IReadOnlyList<string> docIds, CancellationToken cancellationToken);
}
