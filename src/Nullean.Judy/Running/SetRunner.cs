using System.Security.Cryptography;
using System.Text;
using Nullean.Judy.Model;
using Nullean.Judy.Modes;

namespace Nullean.Judy.Running;

/// <summary>How a set is run.</summary>
public sealed class RunOptions
{
	/// <summary>How many queries run at once.</summary>
	public int Concurrency { get; init; } = 4;

	/// <summary>Tuning parameters passed to the target.</summary>
	public IReadOnlyDictionary<string, string> Params { get; init; } = new Dictionary<string, string>();

	/// <summary>Fields that hold semantic_text or vectors, so matching them counts as semantic retrieval.</summary>
	public IReadOnlySet<string> SemanticFields { get; init; } = new HashSet<string>();

	/// <summary>Overrides the set's depth when set.</summary>
	public int? K { get; init; }

	/// <summary>How many times a failing search is tried before the query is recorded as an error.</summary>
	public int Attempts { get; init; } = 3;

	/// <summary>The pause before the first retry; it doubles each time.</summary>
	public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(250);

	/// <summary>Called after each query finishes, with the number finished so far.</summary>
	public Action<int, int>? Progress { get; init; }

	/// <summary>
	/// Tells which judged documents exist. It receives the ids once for the whole set and returns those that are present. A query whose
	/// relevant documents are all absent is marked stale: it still scores as a miss, and the report says why. See <see cref="DocPresence"/>.
	/// </summary>
	public Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlySet<string>>>? Presence { get; init; }
}

/// <summary>What happened to one query.</summary>
/// <param name="Query">The judged query.</param>
/// <param name="Hits">What the target returned, normalised ids; empty after an error.</param>
/// <param name="RequestHash">A short hash of the request, when the target exposes it.</param>
/// <param name="Mode">How the query was retrieved: lexical, semantic, hybrid or unknown.</param>
/// <param name="RequestJson">The request, when the target exposes it.</param>
/// <param name="Error">Why the query failed; a failed query scores as a miss and is reported, never dropped.</param>
/// <param name="Stale">True when every relevant document of the query is missing from the index, so no search could find one. The query still scores as a miss.</param>
public sealed record QueryRun(
	JudgedQuery Query,
	IReadOnlyList<Hit> Hits,
	string? RequestHash,
	string? RequestJson,
	string? Error,
	string? Mode = null,
	bool Stale = false
);

/// <summary>A whole set run against a target.</summary>
public sealed record RunResult(string SetName, string TargetName, int K, IReadOnlyList<QueryRun> Queries);

/// <summary>Runs a judgement set against a target.</summary>
public static class SetRunner
{
	/// <summary>Runs every query, keeping set order. A query that keeps failing is recorded with its error.</summary>
	public static async Task<RunResult> RunAsync(
		JudgementSet set,
		ISearchTarget target,
		IdNormalizer normalizer,
		RunOptions options,
		CancellationToken cancellationToken
	)
	{
		var k = options.K ?? set.K;
		var results = new QueryRun[set.Queries.Count];
		var done = 0;
		using var gate = new SemaphoreSlim(Math.Max(1, options.Concurrency));
		var tasks = set
			.Queries
			.Select(async (query, index) =>
			{
				await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
				try
				{
					results[index] = await RunOneAsync(query, target, normalizer, options, k, cancellationToken).ConfigureAwait(false);
				}
				finally
				{
					gate.Release();
					options.Progress?.Invoke(Interlocked.Increment(ref done), results.Length);
				}
			})
			.ToList();
		await Task.WhenAll(tasks).ConfigureAwait(false);
		if (options.Presence is { } presence)
			await MarkStaleAsync(set, results, presence, cancellationToken).ConfigureAwait(false);
		return new RunResult(set.Name, target.Name, k, results);
	}

	/// <summary>Marks the queries whose relevant documents are all missing from the index. Nothing is dropped or rescored.</summary>
	private static async Task MarkStaleAsync(
		JudgementSet set,
		QueryRun[] results,
		Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlySet<string>>> presence,
		CancellationToken cancellationToken
	)
	{
		var relevant = results.Select(r => r.Query.Ratings.Where(x => x.Value >= set.Threshold).Select(x => x.Key).ToList()).ToList();
		var ids = relevant.SelectMany(r => r).Distinct(StringComparer.Ordinal).ToList();
		if (ids.Count == 0)
			return;
		var present = await presence(ids, cancellationToken).ConfigureAwait(false);
		for (var i = 0; i < results.Length; i++)
		{
			if (relevant[i].Count > 0 && !relevant[i].Any(present.Contains))
				results[i] = results[i] with { Stale = true };
		}
	}

	private static async Task<QueryRun> RunOneAsync(
		JudgedQuery query,
		ISearchTarget target,
		IdNormalizer normalizer,
		RunOptions options,
		int k,
		CancellationToken cancellationToken
	)
	{
		var request = new SearchRequest(query.Q, k, options.Params, query.Id);
		var delay = options.RetryDelay;
		for (var attempt = 1; ; attempt++)
		{
			try
			{
				var outcome = await target.SearchAsync(request, cancellationToken).ConfigureAwait(false);
				var hits = Dedupe(outcome.Hits, normalizer, k);
				return new QueryRun(
					query,
					hits,
					outcome.RequestJson is null ? null : Hash(outcome.RequestJson),
					outcome.RequestJson,
					null,
					outcome.Mode ?? ModeDetector.Detect(outcome.RequestJson, options.SemanticFields)
				);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception e) when (attempt >= options.Attempts)
			{
				return new QueryRun(query, [], null, null, e.Message);
			}
			catch (Exception)
			{
				await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
				delay *= 2;
			}
		}
	}

	/// <summary>Normalises ids and keeps a document's first occurrence only: a page returned twice must not score twice.</summary>
	private static List<Hit> Dedupe(IReadOnlyList<Hit> hits, IdNormalizer normalizer, int k)
	{
		HashSet<string> seen = [with(StringComparer.Ordinal)];
		var list = new List<Hit>();
		foreach (var hit in hits)
		{
			var id = normalizer.Normalize(hit.Id);
			if (seen.Add(id))
				list.Add(hit with { Id = id });
			if (list.Count == k)
				break;
		}

		return list;
	}

	/// <summary>The first 12 hex digits of the SHA-256 of the request.</summary>
	public static string Hash(string requestJson) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(requestJson)))[..12];
}
