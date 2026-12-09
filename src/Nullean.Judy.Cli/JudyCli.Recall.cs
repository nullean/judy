using System.Globalization;
using Nullean.Judy.Running;

namespace Nullean.Judy.Cli;

internal sealed partial class JudyCli
{
	/// <summary>
	/// Measures how closely a target's approximate vector search matches exact search. It samples vectors stored in the index, so the answer is
	/// about the index and not about the queries in a judgement set.
	/// </summary>
	public async Task<int> RecallAsync(string targetSpec, string? configPath, int searches, int topK, CancellationToken cancellationToken) =>
		await Guard(async () =>
		{
			if (searches < 1)
				throw new FormatException("--searches must be 1 or more.");
			if (topK < 1)
				throw new FormatException("--top-k must be 1 or more.");
			var configFile = Resolve(configPath ?? "judy.yaml");
			if (!File.Exists(configFile))
				throw new FormatException($"No configuration at {Relative(configFile)}. Pass --config, or run judy init.");
			var config = Nullean.Judy.Configuration.JudyConfig.Load(configFile);
			var targetConfig = config.Target(targetSpec);
			await using var target = _createTarget(config, targetConfig);
			if (target is not IAnnRecall measurable)
				throw new FormatException(
					$"recall measures approximate vector search, and {targetConfig.Name} is {targetConfig.Kind}. It works on tpuf targets whose namespace has a vector attribute."
				);
			output.WriteLine($"measuring recall on {targetConfig.Name}: {searches} stored vectors as queries, top {topK} each");
			var recall = await measurable.MeasureRecallAsync(searches, topK, cancellationToken).ConfigureAwait(false);
			output.WriteLine(
				$"recall@{topK} {recall.AverageRecall.ToString("0.000", CultureInfo.InvariantCulture)} " +
					$"(approximate search returned {recall.AverageApproximateCount.ToString("0.#", CultureInfo.InvariantCulture)} of the exact " +
					$"{recall.AverageExhaustiveCount.ToString("0.#", CultureInfo.InvariantCulture)} results, on average)"
			);
			output.WriteLine(
				recall.AverageRecall >= 0.95
					? "The approximate search finds what exact search finds, so a poor semantic score comes from the vectors or the model and not from the index."
					: "The approximate search misses part of what exact search finds, so the index loses results the vectors would have ranked. Ask the engine about its index settings before changing the model."
			);
			Next("this samples stored vectors and is billed by Turbopuffer as a few queries. It does not measure your judged queries: judy run does that.");
			return ExitCode.Ok;
		}).ConfigureAwait(false);
}
