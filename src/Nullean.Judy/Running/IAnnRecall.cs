namespace Nullean.Judy.Running;

/// <summary>How closely approximate nearest neighbour search matches exact search, over a sample of the vectors in an index.</summary>
/// <param name="Searches">How many stored vectors were used as queries.</param>
/// <param name="TopK">How many neighbours each search asked for.</param>
/// <param name="AverageRecall">The mean share of the exact top results that the approximate search also returned, from 0 to 1.</param>
/// <param name="AverageExhaustiveCount">The mean number of results the exact search returned.</param>
/// <param name="AverageApproximateCount">The mean number of results the approximate search returned.</param>
public sealed record AnnRecall(int Searches, int TopK, double AverageRecall, double AverageExhaustiveCount, double AverageApproximateCount);

/// <summary>A target whose index can measure its own approximate search. It samples stored vectors, so it describes the index and not one query.</summary>
public interface IAnnRecall
{
	/// <summary>Searches with <paramref name="searches"/> stored vectors and compares each approximate result with the exact one.</summary>
	/// <exception cref="InvalidOperationException">The index has no vector to measure.</exception>
	Task<AnnRecall> MeasureRecallAsync(int searches, int topK, CancellationToken cancellationToken);
}
