using System.Security.Cryptography;
using System.Text;
using Nullean.Judy.Model;
using Nullean.Judy.Running;
using Nullean.Judy.Scoring;

namespace Nullean.Judy.Judging;

/// <summary>What a judging pass did, or would do.</summary>
/// <param name="Planned">Documents that need a label.</param>
/// <param name="Calls">Model calls the pass makes at the start (one per batch of up to five documents of a query).</param>
/// <param name="Labelled">Documents labelled.</param>
/// <param name="Skipped">Documents with neither a title nor text, which cannot be judged.</param>
/// <param name="Failures">Queries whose judging failed, with the reason; the others were still labelled.</param>
/// <param name="OverBudget">Queries left unjudged because the call budget was used up. That is the cap doing its job, not a failure.</param>
public sealed record JudgeReport(int Planned, int Calls, int Labelled, int Skipped, IReadOnlyList<string> Failures, int OverBudget = 0);

/// <summary>Finds the unjudged documents a run returned and has the model label them, filling the cache.</summary>
public static class JudgeRunner
{
	/// <summary>The cache key of a label: query text, document, a hash of what the model read, model and prompt version.</summary>
	public static string KeyFor(string query, string docId, JudgeDoc doc, string model) =>
		Convert.ToHexStringLower(
			SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u0001', query, docId, doc.Title ?? "", Trim(doc.Text), model, LlmJudge.PromptVersion)))
		)[..16];

	/// <summary>
	/// Labels the top-k documents of <paramref name="run"/> that no person has judged and the cache has no current label for.
	/// Approved and rejected labels are never asked again. With <paramref name="dryRun"/> nothing is sent.
	/// </summary>
	public static async Task<JudgeReport> RunAsync(
		JudgementSet set,
		RunResult run,
		IdNormalizer normalizer,
		JudgeCache cache,
		LlmJudge judge,
		int maxCalls,
		bool dryRun,
		int concurrency,
		CancellationToken cancellationToken
	)
	{
		var humans = LabelBook.Create(set, normalizer, null, includeLlm: false);
		List<(QueryRun Run, List<(Running.Hit Hit, JudgeDoc Doc, string Key)> Docs)> work = [];
		var skipped = 0;
		foreach (var queryRun in run.Queries)
		{
			List<(Running.Hit, JudgeDoc, string)> docs = [];
			foreach (var hit in queryRun.Hits.Take(run.K))
			{
				if (humans.Get(queryRun.Query.Id, hit.Id) is not null)
					continue;
				if (string.IsNullOrWhiteSpace(hit.Title) && string.IsNullOrWhiteSpace(hit.Text))
				{
					skipped++;
					continue;
				}

				var doc = new JudgeDoc(hit.Id, hit.Title, hit.Text);
				var key = KeyFor(queryRun.Query.Q, hit.Id, doc, judge.Model);
				var current = cache.Current(queryRun.Query.Id, hit.Id);
				if (current is { Status: LabelStatus.Approved or LabelStatus.Rejected } || current?.Key == key)
					continue;
				docs.Add((hit, doc, key));
			}

			if (docs.Count > 0)
				work.Add((queryRun, docs));
		}

		var calls = work.Sum(w => (w.Docs.Count + 4) / 5);
		var planned = work.Sum(w => w.Docs.Count);
		if (dryRun)
			return new JudgeReport(planned, calls, 0, skipped, []);

		var labelled = 0;
		var overBudget = 0;
		List<string> failures = [];
		var budget = maxCalls;
		var lockObject = new Lock();
		using var gate = new SemaphoreSlim(Math.Max(1, concurrency));
		await Task.WhenAll(work.Select(async item =>
		{
			var needed = (item.Docs.Count + 4) / 5;
			lock (lockObject)
			{
				if (budget < needed)
				{
					overBudget++;
					return;
				}

				budget -= needed;
			}

			await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				var verdicts = await judge.JudgeAsync(
					item.Run.Query.Q,
					item.Run.Query.Intent,
					[.. item.Docs.Select(d => d.Doc)],
					cancellationToken
				).ConfigureAwait(false);
				lock (lockObject)
				{
					for (var i = 0; i < verdicts.Count; i++)
					{
						var (hit, doc, key) = item.Docs[i];
						cache.Add(
							new LlmLabel(
								item.Run.Query.Id,
								hit.Id,
								verdicts[i].Grade,
								judge.Model,
								LlmJudge.PromptVersion,
								key,
								verdicts[i].Rationale,
								doc.Title,
								Snippet(doc.Text)
							)
						);
						labelled++;
					}
				}
			}
			catch (Exception e) when (e is not OperationCanceledException)
			{
				lock (lockObject)
					failures.Add($"{item.Run.Query.Q}: {e.Message}");
			}
			finally
			{
				gate.Release();
			}
		})).ConfigureAwait(false);

		return new JudgeReport(planned, calls, labelled, skipped, failures, overBudget);
	}

	private static string Trim(string? text) => text is null ? "" : text.Length <= LlmJudge.MaxTextChars ? text : text[..LlmJudge.MaxTextChars];

	private static string? Snippet(string? text) =>
		string.IsNullOrWhiteSpace(text) ? null : text.ReplaceLineEndings(" ").Trim() is var t && t.Length <= 200 ? t : t[..200] + "...";
}
