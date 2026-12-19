using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nullean.Judy.Advising;
using Nullean.Judy.Backends;
using Nullean.Judy.Cli.Ui;
using Nullean.Judy.Comparing;
using Nullean.Judy.Configuration;
using Nullean.Judy.Docs;
using Nullean.Judy.Elasticsearch;
using Nullean.Judy.Import;
using Nullean.Judy.Judging;
using Nullean.Judy.Model;
using Nullean.Judy.Running;
using Nullean.Judy.Yaml;

namespace Nullean.Judy.Cli;

internal sealed partial class JudyCli
{
	/// <summary>Reads the stage from the files in the folder. A state file is never trusted over them.</summary>
	internal static GuideStage DetectStage(string folder)
	{
		if (!File.Exists(Path.Combine(folder, "judy.yaml")))
			return GuideStage.SetUp;
		var sets = Directory.GetFiles(folder, "*.judgements.yaml");
		if (sets.Length == 0)
			return GuideStage.Queries;
		foreach (var file in sets)
		{
			var set = JudgementSet.Load(file);
			var cache = JudgeCache.Load(JudgeCache.PathFor(file));
			if (cache.Entries.Any(e => e.Status == LabelStatus.Pending))
				return GuideStage.Judge;
			var rated = cache.Entries.Where(e => e.Status == LabelStatus.Approved).Select(e => e.QueryId).ToHashSet(StringComparer.Ordinal);
			if (set.Queries.Any(q => q.Answerable && q.Ratings.Count == 0 && !rated.Contains(q.Id)))
				return GuideStage.Judge;
		}

		return GuideStage.Improve;
	}

	/// <summary>
	/// Walks a person from an index to a search that is measured good, one stage at a time, and can be run again at any time: it reads
	/// the files each run to see which stage is next. Asks before every step that costs a model call or leaves the machine.
	/// </summary>
	public async Task<int> GuideAsync(string? directory, IUi ui, IElasticDocs docs, TextReader input, CancellationToken cancellationToken) =>
		await Guard(async () =>
		{
			var folder = Resolve(directory ?? ".");
			Directory.CreateDirectory(folder);
			ui.Heading("judy guide");
			ui.Say(
				"This guide helps you check and improve your search. It asks a few questions and does one step at a time. " +
					"You can stop at any point and run it again later: it reads your files and carries on where you left off."
			);
			var state = GuideState.Load(folder);
			for (var round = 0; round < 12; round++)
			{
				var stage = DetectStage(folder);
				ui.Heading(StageTitle(stage));
				state = GuideState.Load(folder);
				var progressed = stage switch
				{
					GuideStage.SetUp => await GuideSetUpAsync(ui, docs, folder, state, cancellationToken).ConfigureAwait(false),
					GuideStage.Queries => await GuideQueriesAsync(ui, folder, cancellationToken).ConfigureAwait(false),
					GuideStage.Judge => await GuideJudgeAsync(ui, folder, input, cancellationToken).ConfigureAwait(false),
					_ => await GuideImproveAsync(ui, docs, folder, input, cancellationToken).ConfigureAwait(false),
				};
				if (!progressed)
					break;
				if (stage == GuideStage.Improve)
					break;
				if (!await ui.ConfirmAsync("Go on to the next step?", true, cancellationToken).ConfigureAwait(false))
				{
					ui.Hint("run judy guide again when you are ready.");
					break;
				}
			}

			return ExitCode.Ok;
		}).ConfigureAwait(false);

	private static string StageTitle(GuideStage stage) => stage switch
	{
		GuideStage.SetUp => "Step 1: set up (no judy.yaml yet)",
		GuideStage.Queries => "Step 2: queries (nothing to measure yet)",
		GuideStage.Judge => "Step 3: judge (some queries have no rated pages)",
		_ => "Step 4: improve (your queries are rated)",
	};

	// ------------------------------------------------------------ set up

	internal async Task<bool> GuideSetUpAsync(IUi ui, IElasticDocs docs, string folder, GuideState state, CancellationToken cancellationToken)
	{
		var engine = await ui.ChooseAsync(
			"Which search engine do you use?",
			[
				new Choice("Elasticsearch", "An index, alias or data stream on a cluster."),
				new Choice("Turbopuffer", "A namespace. judy reads its schema and writes BM25, semantic and hybrid requests."),
			],
			0,
			cancellationToken
		).ConfigureAwait(false);
		if (engine == 1)
			return await GuideSetUpTurbopufferAsync(ui, folder, state, cancellationToken).ConfigureAwait(false);
		ui.Panel(
			"What I need first",
			"A cluster to reach, and the index to search.\nI keep only the names of environment variables in judy.yaml, never their values."
		);
		var urlVar = "ES_URL";
		var keyVar = "ES_API_KEY";
		if (string.IsNullOrEmpty(environment(urlVar)) || string.IsNullOrEmpty(environment(keyVar)))
		{
			ui.Say("ES_URL and ES_API_KEY are not both set in this shell. Name the variables that hold your cluster URL and API key.");

			Task<string?> IsSet(string name) =>
				Task.FromResult<string?>(string.IsNullOrEmpty(environment(name)) ? $"{name} is not set in this shell. Set it, or name another variable." : null);

			urlVar = await ui.AskAsync("Environment variable with the cluster URL", "ES_URL", cancellationToken, IsSet).ConfigureAwait(false);
			keyVar = await ui.AskAsync("Environment variable with the API key", "ES_API_KEY", cancellationToken, IsSet).ConfigureAwait(false);
			if (string.IsNullOrEmpty(environment(urlVar)) || string.IsNullOrEmpty(environment(keyVar)))
			{
				ui.Warn("Those variables are not set. Set them, then run judy guide again. Nothing was written.");
				return false;
			}
		}
		else
			ui.Say("Using ES_URL and ES_API_KEY from your environment.");

		var candidates = await IndexCandidatesAsync(ui, urlVar, keyVar, cancellationToken).ConfigureAwait(false);
		var index = await ui.PickOrAskAsync(
			"Which index, alias or data stream should I search?",
			candidates,
			state.Index,
			cancellationToken,
			name => IndexProblemAsync(urlVar, keyVar, name, candidates, cancellationToken)
		).ConfigureAwait(false);
		if (string.IsNullOrWhiteSpace(index))
		{
			ui.Warn("I need an index name to go on.");
			return false;
		}

		var mode = await ui.ChooseAsync(
			"How does your search build its request?",
			[
				new Choice("static", "A Query DSL file that judy sends. Best when you have no search code yet, or the request is one JSON file."),
				new Choice("builder", "A command prints the request your product sends (as essc does for docs-builder). judy measures the real thing."),
			],
			0,
			cancellationToken
		).ConfigureAwait(false);
		var judge = await ChooseJudgeAsync(ui, cancellationToken).ConfigureAwait(false);

		var code = mode == 0
			? await InitAsync(index, "env:" + urlVar, "env:" + keyVar, "live", null, folder, false, cancellationToken, null, true).ConfigureAwait(false)
			: await WriteBuilderConfigAsync(ui, folder, index, urlVar, keyVar, cancellationToken).ConfigureAwait(false);
		if (code != ExitCode.Ok)
			return false;
		var inference = judge == 0 ? await FindChatEndpointAsync(ui, urlVar, keyVar, cancellationToken).ConfigureAwait(false) : null;
		if (judge == 0 && inference is null)
		{
			ui.Warn("I found no chat endpoint on the cluster, so the judge is Anthropic. Set ANTHROPIC_API_KEY before you judge.");
			judge = 1;
		}

		SetJudgeLine(
			folder,
			judge == 0 ? $"judge: {{provider: eis, cluster: live, inference_id: \"{inference}\"}}" : "judge: {provider: anthropic, model: claude-haiku-5-5}"
		);
		state = state with { Index = index, Mode = mode == 0 ? "static" : "builder", Judge = judge == 0 ? "eis" : "anthropic" };
		state.Save(folder);
		ui.Say("judy.yaml is written. The URL and key stay as env: references, so nothing secret is on disk.");

		state = await GuideBriefAsync(ui, folder, state, cancellationToken).ConfigureAwait(false);
		if (mode == 0)
			await GuideDocsRequestAsync(ui, docs, folder, state, cancellationToken).ConfigureAwait(false);
		return true;
	}

	/// <summary>
	/// Set-up for a Turbopuffer namespace: the region and key as environment variable names, the namespace, then the same starter <c>judy init</c> writes.
	/// The judge is Anthropic, because the Elastic Inference Service is a feature of an Elasticsearch cluster. The Elastic docs are not asked.
	/// </summary>
	private async Task<bool> GuideSetUpTurbopufferAsync(IUi ui, string folder, GuideState state, CancellationToken cancellationToken)
	{
		ui.Panel(
			"What I need first",
			"A Turbopuffer region and API key, and the namespace to search.\nI keep only the names of environment variables in judy.yaml, never their values."
		);
		var regionVar = "TURBOPUFFER_REGION";
		var keyVar = "TURBOPUFFER_API_KEY";
		if (string.IsNullOrEmpty(environment(regionVar)) || string.IsNullOrEmpty(environment(keyVar)))
		{
			ui.Say("TURBOPUFFER_REGION and TURBOPUFFER_API_KEY are not both set in this shell. Name the variables that hold your region and API key.");

			Task<string?> IsSet(string name) =>
				Task.FromResult<string?>(string.IsNullOrEmpty(environment(name)) ? $"{name} is not set in this shell. Set it, or name another variable." : null);

			regionVar = await ui.AskAsync(
				"Environment variable with the region, such as gcp-us-central1",
				"TURBOPUFFER_REGION",
				cancellationToken,
				IsSet
			).ConfigureAwait(false);
			keyVar = await ui.AskAsync("Environment variable with the API key", "TURBOPUFFER_API_KEY", cancellationToken, IsSet).ConfigureAwait(false);
			if (string.IsNullOrEmpty(environment(regionVar)) || string.IsNullOrEmpty(environment(keyVar)))
			{
				ui.Warn("Those variables are not set. Set them, then run judy guide again. Nothing was written.");
				return false;
			}
		}
		else
			ui.Say("Using TURBOPUFFER_REGION and TURBOPUFFER_API_KEY from your environment.");

		var ns = await ui.AskAsync("Which namespace should I search?", state.Index, cancellationToken).ConfigureAwait(false);
		if (string.IsNullOrWhiteSpace(ns))
		{
			ui.Warn("I need a namespace name to go on.");
			return false;
		}

		var code = await InitAsync(
			ns,
			null,
			"env:" + keyVar,
			"live",
			null,
			folder,
			false,
			cancellationToken,
			null,
			true,
			BackendRegistry.Turbopuffer,
			"env:" + regionVar
		).ConfigureAwait(false);
		if (code != ExitCode.Ok)
			return false;
		SetJudgeLine(folder, "judge: {provider: anthropic, model: claude-haiku-5-5}");
		if (string.IsNullOrEmpty(environment("ANTHROPIC_API_KEY")))
			ui.Warn("The judge is Anthropic. Set ANTHROPIC_API_KEY before you judge.");
		state = state with { Index = ns, Mode = "static", Judge = "anthropic" };
		state.Save(folder);
		ui.Say("judy.yaml is written. The region and key stay as env: references, so nothing secret is on disk.");
		await GuideBriefAsync(ui, folder, state, cancellationToken).ConfigureAwait(false);
		return true;
	}

	/// <summary>The aliases and indices of the cluster a person is likely to search: no dot-indices, aliases first, the biggest indices next. Empty when the cluster cannot say.</summary>
	private static async Task<IReadOnlyList<string>> IndexCandidatesAsync(IUi ui, string urlVar, string keyVar, CancellationToken cancellationToken)
	{
		try
		{
			using var client = new EsClient(ConfigValue.Require("env:" + urlVar, "url"), ConfigValue.Resolve("env:" + keyVar, "api key"), null, null);
			return await ui.WorkAsync("Looking at your cluster", async () =>
			{
				var aliases = await client.GetAsync("/_cat/aliases?format=json&h=alias", cancellationToken).ConfigureAwait(false);
				var indices = await client.GetAsync("/_cat/indices?format=json&h=index,docs.count&s=docs.count:desc", cancellationToken).ConfigureAwait(false);
				return (IReadOnlyList<string>)[
					.. (aliases as JsonArray ?? [])
						.Select(a => a?["alias"]?.GetValue<string>())
						.Concat((indices as JsonArray ?? []).Select(i => i?["index"]?.GetValue<string>()))
						.OfType<string>()
						.Where(n => !n.StartsWith('.'))
						.Distinct(StringComparer.Ordinal)
						.Take(30),
				];
			}).ConfigureAwait(false);
		}
		catch (Exception e) when (e is HttpRequestException or InvalidOperationException or FormatException or IOException or TaskCanceledException)
		{
			return [];
		}
	}

	/// <summary>Why an index name cannot be used, or null when the cluster knows it. A cluster that cannot be asked accepts the name, and the next step shows the problem.</summary>
	private static async Task<string?> IndexProblemAsync(
		string urlVar,
		string keyVar,
		string name,
		IReadOnlyList<string> candidates,
		CancellationToken cancellationToken
	)
	{
		try
		{
			using var client = new EsClient(ConfigValue.Require("env:" + urlVar, "url"), ConfigValue.Resolve("env:" + keyVar, "api key"), null, null);
			await client.GetAsync($"/{Uri.EscapeDataString(name).Replace("%2C", ",", StringComparison.Ordinal)}/_mapping", cancellationToken).ConfigureAwait(
				false
			);
			return null;
		}
		catch (HttpRequestException e) when (e.Message.Contains("404", StringComparison.Ordinal))
		{
			var close = candidates
				.Where(c => c.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(c, StringComparison.OrdinalIgnoreCase))
				.Take(3)
				.ToList();
			return $"No index, alias or data stream is named '{name}'." + (close.Count > 0 ? " Did you mean " + string.Join(", ", close) + "?" : "") +
				" Try again.";
		}
		catch (Exception e) when (e is HttpRequestException or InvalidOperationException or FormatException or IOException or TaskCanceledException)
		{
			return null;
		}
	}

	private async Task<int> ChooseJudgeAsync(IUi ui, CancellationToken cancellationToken)
	{
		var haveAnthropic = !string.IsNullOrEmpty(environment("ANTHROPIC_API_KEY"));
		return await ui.ChooseAsync(
			"Which model rates the pages your search returns (the judge)?",
			[
				new Choice("EIS", "A chat model on your Elasticsearch cluster. No extra key. Needs a chat_completion endpoint."),
				new Choice(
					"Anthropic",
					haveAnthropic
						? "Claude through the Anthropic API. Your ANTHROPIC_API_KEY is set."
						: "Claude through the Anthropic API. Needs ANTHROPIC_API_KEY, which is not set."
				),
			],
			haveAnthropic ? 1 : 0,
			cancellationToken
		).ConfigureAwait(false);
	}

	/// <summary>Finds a chat-completion inference endpoint on the cluster, preferring a Haiku model for its price. Null when there is none.</summary>
	private static async Task<string?> FindChatEndpointAsync(IUi ui, string urlVar, string keyVar, CancellationToken cancellationToken)
	{
		try
		{
			using var client = new EsClient(ConfigValue.Require("env:" + urlVar, "url"), ConfigValue.Resolve("env:" + keyVar, "api key"), null, null);
			var response = await ui.WorkAsync(
				"Looking for chat endpoints on the cluster",
				() => client.GetAsync("/_inference/_all", cancellationToken)
			).ConfigureAwait(false);
			var ids = (response["endpoints"] as JsonArray ?? [])
				.Where(e => e?["task_type"]?.GetValue<string>() == "chat_completion")
				.Select(e => e?["inference_id"]?.GetValue<string>())
				.OfType<string>()
				.ToList();
			return ids.FirstOrDefault(i => i.Contains("haiku", StringComparison.OrdinalIgnoreCase)) ?? ids.FirstOrDefault();
		}
		catch (Exception e) when (e is HttpRequestException or InvalidOperationException or FormatException or IOException or TaskCanceledException)
		{
			ui.Warn("I could not list the endpoints: " + e.Message);
			return null;
		}
	}

	/// <summary>Replaces the <c>judge:</c> line of the starter configuration.</summary>
	private static void SetJudgeLine(string folder, string line)
	{
		var path = Path.Combine(folder, "judy.yaml");
		var lines = File.ReadAllLines(path).Where(l => !l.StartsWith("judge:", StringComparison.Ordinal)).ToList();
		lines.Add(line);
		File.WriteAllText(path, string.Join('\n', lines) + "\n");
	}

	private static async Task<int> WriteBuilderConfigAsync(
		IUi ui,
		string folder,
		string index,
		string urlVar,
		string keyVar,
		CancellationToken cancellationToken
	)
	{
		ui.Say("Give the command that prints one request as JSON for the query on its input. It runs in this folder.");
		var command = await ui.AskAsync("The command, for example: dotnet tools/essc.dll search build-request", null, cancellationToken).ConfigureAwait(false);
		if (string.IsNullOrWhiteSpace(command))
		{
			ui.Warn("I need a command. Nothing was written.");
			return ExitCode.Usage;
		}

		var id = await ui.AskAsync("Which field identifies a document?", "_id", cancellationToken).ConfigureAwait(false);
		var title = await ui.AskAsync("Which field holds its title?", "title", cancellationToken).ConfigureAwait(false);
		var text = await ui.AskAsync("Which fields hold its text? Comma separated.", "body", cancellationToken).ConfigureAwait(false);
		var words = string.Join(", ", ShellWords.Split(command).Select(w => JsonSerializer.Serialize(w, GuideJson.Default.String)));
		var yaml = $"connections:\n  live: {{backend: elasticsearch, url: \"env:{urlVar}\", api_key: \"env:{keyVar}\"}}\n" +
			$"docs: {{id: {id}, title: {title}, text: [{string.Join(", ", text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))}]}}\n" +
			$"targets:\n  main:\n    builder: {{connection: live, command: [{words}], lifetime: process}}\n";
		Write(Path.Combine(folder, "judy.yaml"), yaml);
		ui.Say($"I wrote judy.yaml with a builder target, main, for index {index}. Judy checks the request when it first runs a query.");
		await Task.CompletedTask.ConfigureAwait(false);
		return ExitCode.Ok;
	}

	// ------------------------------------------------------------ the brief

	private async Task<GuideState> GuideBriefAsync(IUi ui, string folder, GuideState state, CancellationToken cancellationToken)
	{
		var words = await ui.AskAsync("In a sentence or two: who searches this index, and what do they want to find?", null, cancellationToken).ConfigureAwait(
			false
		);
		if (string.IsNullOrWhiteSpace(words))
		{
			ui.Hint("no brief yet. Run judy guide again to write one.");
			return state;
		}

		var brief = words.Trim();
		try
		{
			var config = JudyConfig.Load(Path.Combine(folder, "judy.yaml"));
			var chat = _createChat(config, null, null, 1024);
			var written = await ui.WorkAsync(
				"Writing the brief",
				() => chat.CompleteAsync(BriefSystem, "What the person said:\n" + words, cancellationToken)
			).ConfigureAwait(false);
			if (!string.IsNullOrWhiteSpace(written))
				brief = written.Trim();
		}
		catch (Exception e) when (e is FormatException or HttpRequestException or InvalidOperationException or JudgeTruncatedException)
		{
			ui.Warn("The judge model is not ready yet (" + e.Message + "), so I keep your own words as the brief.");
		}

		ui.Say("This brief steers how queries are written and pages are judged. It never changes the search itself:");
		ui.Say(brief);
		var edited = await ui.AskAsync("Press Enter to keep it, or type a replacement.", brief, cancellationToken).ConfigureAwait(false);
		state = state with { Brief = edited };
		state.Save(folder);
		return state;
	}

	internal const string BriefSystem =
		"You write a short brief for people who tune a search. From the person's words, write one paragraph of at most four sentences: who searches, what they look for, what a good result is, and what a bad one is. Use plain words. Add nothing the person did not say. Reply with the paragraph only.";

	// ------------------------------------------------------------ the first request, from the docs

	/// <summary>The questions judy may send to the Elastic docs. They are general: never an index name, a field, a query or a URL.</summary>
	internal static readonly string[] DocsQuestions =
	[
		"How do I boost a title field over body fields in a multi_match query, and when should I use best_fields or cross_fields?",
	];

	internal async Task GuideDocsRequestAsync(IUi ui, IElasticDocs docs, string folder, GuideState state, CancellationToken cancellationToken)
	{
		var templatePath = Path.Combine(folder, "queries", "lexical.json");
		if (!File.Exists(templatePath))
			return;
		ui.Panel(
			"A better first request",
			"judy ships with a few proven ways to write a search request (a title boost, typo tolerance, a semantic or hybrid search).\n" +
				"The judge model you chose drafts a first request from them and your brief. Nothing leaves your machine for that, except what the judge model gets.\n" +
				"You see the draft and accept or refuse it. Your starter request is kept either way."
		);
		var advice = await ExtraAdviceAsync(
			ui,
			docs,
			folder,
			state,
			"Add advice from the Elastic docs?",
			DocsQuestions[0],
			"The recipes are judy's own. The Elastic docs can add current advice. Optional: it is one general question, and you can skip it.",
			cancellationToken
		).ConfigureAwait(false);
		var current = File.ReadAllText(templatePath);
		var config = JudyConfig.Load(Path.Combine(folder, "judy.yaml"));
		string reply;
		try
		{
			var chat = _createChat(config, null, null, 4096);
			reply = await ui.WorkAsync(
				"Drafting a request",
				() => chat.CompleteAsync(DraftSystem, DraftPrompt(GuideState.Load(folder).Brief, current, advice), cancellationToken)
			).ConfigureAwait(false);
		}
		catch (Exception e) when (e is FormatException or HttpRequestException or InvalidOperationException or JudgeTruncatedException)
		{
			ui.Warn("The judge model could not draft a request (" + e.Message + "). I keep the starter request.");
			return;
		}

		var draft = ExtractJson(reply);
		var problem = draft is null ? "the answer holds no JSON object" : Suggester.Check("dsl", draft);
		if (problem is not null)
		{
			ui.Warn("The drafted request cannot run (" + problem + "), so I keep the starter request.");
			return;
		}

		ui.Say("The draft, written from judy's recipes and your brief" + (advice is null ? ":" : " and the Elastic docs advice:"));
		ui.Say(draft!);
		if (
			!await ui.ConfirmAsync(
				"Use it as your first request? The starter is kept as queries/lexical.starter.json.",
				true,
				cancellationToken,
				spends: true
			).ConfigureAwait(false)
		)
			return;
		File.Copy(templatePath, Path.Combine(folder, "queries", "lexical.starter.json"), true);
		Write(templatePath, draft! + "\n");
		ui.Say("queries/lexical.json now holds the draft. Judging later tells you whether it beats the starter.");
	}

	/// <summary>
	/// Asks the person whether the Elastic docs may be asked one general question, and asks it. Returns the answer, or null when the person
	/// said no, said no before, or the docs gave nothing: the guide goes on with its own recipes in every case.
	/// </summary>
	private static async Task<string?> ExtraAdviceAsync(
		IUi ui,
		IElasticDocs docs,
		string folder,
		GuideState state,
		string title,
		string question,
		string why,
		CancellationToken cancellationToken
	)
	{
		if (state.DocsAllowed is false)
			return null;
		ui.Panel(title, why + "\nSent: this one question, and nothing else:\n  " + question + "\nNot sent: your index, fields, queries, brief or cluster.");
		if (!await ui.ConfirmAsync("Ask the Elastic docs?", true, cancellationToken, spends: true).ConfigureAwait(false))
		{
			(state with { DocsAllowed = false }).Save(folder);
			ui.Hint("I go on with judy's own recipes. To be asked again, delete the docs line in .judy/guide.yaml.");
			return null;
		}

		(state with { DocsAllowed = true }).Save(folder);
		var answer = await ui.WorkAsync("Asking the Elastic docs", () => docs.AskAsync(question, cancellationToken)).ConfigureAwait(false);
		if (!answer.Available || string.IsNullOrWhiteSpace(answer.Value))
		{
			ui.Warn($"The Elastic docs did not answer ({answer.Unavailable ?? "empty answer"}). I go on with judy's own recipes.");
			return null;
		}

		if (answer.Partial)
			ui.Warn("The answer was cut short. I use what arrived.");
		return answer.Value;
	}

	internal const string DraftSystem =
		"You write Elasticsearch search request bodies as Query DSL JSON. Keep the placeholders {{query}} and {{size}} and any {{params.NAME}} exactly as in the current request. Change the query, the fields and the boosts, not the placeholders. Reply with one JSON object only, no prose.";

	internal static string DraftPrompt(string? brief, string current, string? docsAdvice) =>
		"What the search is for:\n" + (brief ?? "(not given)") + "\n\nThe current request:\n" + current + "\n\nSearch recipes from judy:\n" + Nullean
			.Judy
			.Knowledge
			.SearchRecipes
			.ForPrompt() + (docsAdvice is null ? "" : "\n\nAdvice from the Elastic docs:\n" + docsAdvice) +
			"\n\nWrite an improved request that uses the same fields.";

	/// <summary>The first JSON object in a model's text, which may sit in a code fence.</summary>
	internal static string? ExtractJson(string text)
	{
		var start = text.IndexOf('{', StringComparison.Ordinal);
		var end = text.LastIndexOf('}');
		if (start < 0 || end <= start)
			return null;
		try
		{
			return JsonNode.Parse(text[start..(end + 1)])?.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
		}
		catch (JsonException)
		{
			return null;
		}
	}

	/// <summary>The question before model calls: which model, where it runs, and what an n does. The count is the line printed just above it.</summary>
	private static string CallsQuestion(string folder)
	{
		var where = GuideState.Load(folder).Judge switch
		{
			"eis" => "the chat model on your Elasticsearch cluster (EIS)",
			"anthropic" => "Anthropic's API",
			_ => "your judge model",
		};
		return $"Send those calls to {where}? Answer n and nothing is sent; you can run judy guide again.";
	}

	// ------------------------------------------------------------ queries

	internal async Task<bool> GuideQueriesAsync(IUi ui, string folder, CancellationToken cancellationToken)
	{
		var picks = await GuideExamplesAsync(ui, folder, cancellationToken).ConfigureAwait(false);
		var sourced = await GuideQueriesFromSourceAsync(ui, folder, cancellationToken).ConfigureAwait(false);
		var written = picks.Count > 0 && await WriteExamplesAsync(ui, picks, folder, cancellationToken).ConfigureAwait(false);
		return sourced || written;
	}

	/// <summary>A query a person gave as an example, the document they say should be first, and why.</summary>
	internal sealed record ExamplePick(string Query, string? Id, string? Why, bool First, string? Verdict = null);

	private static readonly (string Kind, string Prompt, bool Prefix)[] ExampleKinds =
	[
		("a single letter", "A single letter someone types first, such as b (Enter to skip):", true),
		("the start of a word", "The first letters of a word, such as bulk ind (Enter to skip):", true),
		("a word that exists in your documents", "A word or name your documents contain (Enter to skip):", false),
		("a description without the exact words", "How someone describes what they want, in their own words (Enter to skip):", false),
	];

	private const int ExamplePool = 30;
	private const int ExampleMaxPool = 300;
	private const int ExamplePageSize = 10;

	/// <summary>
	/// Asks for a few example queries, shows what the search returns for each, and asks which document should be first and why. Each
	/// answer is a person's judgement: it becomes a rating of 3, the query's intent and a required rank of 1, so it anchors the scores
	/// and tells the LLM judge what a good result is. Writes nothing itself, and returns the picks for <see cref="WriteExamplesAsync"/>.
	/// </summary>
	internal async Task<List<ExamplePick>> GuideExamplesAsync(IUi ui, string folder, CancellationToken cancellationToken)
	{
		List<ExamplePick> picks = [];
		var configFile = Path.Combine(folder, "judy.yaml");
		if (!File.Exists(configFile))
			return picks;
		var config = JudyConfig.Load(configFile);
		var spec = config.Targets.Values.FirstOrDefault(t => t.Kind != "run")?.Name;
		if (spec is null)
			return picks;
		await using var target = _createTarget(config, config.Target(spec));

		ui.Say(
			"Next, you try four searches and judge what comes back. For each search you see the results, say whether the page is good or bad, and tick the reasons. " +
				"You do not need to know the best answer. A reason such as \"it matches a word, not what I meant\" is enough. " +
				"The judge model later follows your reasons when it grades the other results."
		);
		var number = 0;
		foreach (var (kind, prompt, prefix) in ExampleKinds)
		{
			number++;
			if (ui.Interactive)
			{
				// each example gets a heading, with what is locked in under it. Nothing is cleared, so earlier results stay in the scrollback
				ui.Heading($"Example {number} of {ExampleKinds.Length}: {kind}");
				if (number == 1)
					ui.Say("Type a search below and the results appear as you type. Enter on an empty search skips the example. Ctrl+C quits.");
				if (picks.Count > 0)
					ui.Summary(
						"Locked in so far",
						[
							.. picks.Select(
								x => (IReadOnlyList<string>)[x.Query, x.Verdict ?? "", x.Id ?? "", x.Why is { Length: > 70 } w ? w[..69] + "…" : x.Why ?? ""]
							),
						]
					);
			}

			var targetParams = config.Target(spec).Params;
			var prefixSearch = prefix ? (target as IPrefixSearch)?.PrefixSearch : null;
			var usePrefix = prefixSearch is not null;
			string? prefixError = null;

			async Task<IReadOnlyList<Hit>> SearchFor(string text, int size)
			{
				if (usePrefix)
				{
					try
					{
						return (await prefixSearch!(new SearchRequest(text, size, targetParams), cancellationToken).ConfigureAwait(false)).Hits;
					}
					catch (Exception e) when (e is not OperationCanceledException)
					{
						// the engine refused the changed request: show what the normal request finds, and say so afterwards
						prefixError = e.Message;
						usePrefix = false;
					}
				}

				return (await target.SearchAsync(new SearchRequest(text, size, targetParams), cancellationToken).ConfigureAwait(false)).Hits;
			}

			// 1. look: at a terminal the table follows the query as it is typed. Anywhere else the same is asked line by line.
			var looked = await ui.ExploreAsync(
				new ExplorerRequest(
					prompt.Replace(" (Enter to skip):", ""),
					usePrefix ? "Matches the START of words, so a letter or the start of a word finds something." : null,
					(text, size, _) => SearchFor(text, size),
					ExamplePageSize,
					ExamplePool,
					ExampleMaxPool
				),
				cancellationToken
			).ConfigureAwait(false);
			string query;
			IReadOnlyList<Hit> hits;
			if (looked is not null)
			{
				query = looked.Query.Trim();
				hits = looked.Hits ?? [];
				if (prefixError is not null)
					ui.Warn($"The prefix search failed ({prefixError}), so these are the results of your normal request.");
			}
			else
			{
				query = (await ui.AskAsync(prompt, "", cancellationToken).ConfigureAwait(false)).Trim();
				if (query.Length == 0)
					continue;
				try
				{
					hits = await SearchFor(query, ExamplePool).ConfigureAwait(false);
				}
				catch (Exception e) when (e is not OperationCanceledException)
				{
					ui.Warn($"The search for \"{query}\" failed: {e.Message}");
					continue;
				}

				if (prefixError is not null)
					ui.Warn($"The prefix search failed ({prefixError}), so these are the results of your normal request.");
				if (usePrefix)
					ui.Say(
						$"Showing documents whose words START with \"{query}\" (a prefix search), because your request matches whole words and would find almost nothing for {kind}."
					);
				await PickDocumentAsync(
					ui,
					kind,
					query,
					hits,
					size => SearchFor(query, size),
					usePrefix,
					null,
					config,
					cancellationToken,
					browseOnly: true
				).ConfigureAwait(false);
			}

			if (query.Length == 0)
				continue;
			if (picks.Any(p => string.Equals(p.Query, query, StringComparison.OrdinalIgnoreCase)))
			{
				ui.Warn($"You already gave \"{query}\".");
				continue;
			}

			// 2 to 4. At a terminal one form takes the verdict, the reasons, the person's own words and the best result, and lets them go back and
			// change an answer before they submit. Anywhere else the same questions are asked one by one.
			ReviewState? form = null;
			if (looked is not null)
				while (true)
				{
					var state = form ?? new ReviewState();
					var action = await ui.ReviewAsync(
						new ReviewRequest(query, state, ExampleReasons.Menu(true), ExampleReasons.Menu(false)),
						cancellationToken
					).ConfigureAwait(false);
					if (action is null)
						break;
					form = state;
					if (action != ReviewAction.Pick)
						break;
					var chosen = await ui.ExploreAsync(
						new ExplorerRequest(
							$"Which is the best result for \"{query}\"?",
							null,
							(text, size, _) => SearchFor(text, size),
							ExamplePageSize,
							ExamplePool,
							ExampleMaxPool,
							PickMode: true,
							Query: query
						),
						cancellationToken
					).ConfigureAwait(false);
					if (chosen?.Picked is { } best)
					{
						state.BestId = best.Id;
						state.BestTitle = best.Title;
					}
				}

			bool good;
			string? id = null;
			string? intent;
			bool firstPlace;
			if (form is not null)
			{
				if (form.Skipped || form.Verdict is not (0 or 1))
					continue;
				good = form.Verdict == 0;
				id = form.BestId is null ? null : config.Normalizer.Normalize(form.BestId);
				(intent, firstPlace) = ExampleReasons.Compose(good, [.. form.Ticked], form.Words.Trim());
			}
			else
			{
				// 2. the verdict on the page
				var verdictIndex = await ui.ChooseAsync(
					$"Is this a good page of results for \"{query}\"?",
					[
						new Choice("👍 good", "the results are what someone typing this would want", "green"),
						new Choice("👎 bad", "something is wrong with them, even if you cannot say what yet", "red"),
						new Choice("🤷 not sure", "skip this example", "grey"),
					],
					2,
					cancellationToken
				).ConfigureAwait(false);
				if (verdictIndex == 2)
					continue;
				good = verdictIndex == 0;

				// 3. why: a menu to tick from, then the person's own words
				var ticked = await ui.ChooseManyAsync(
					good ? "What makes it good? Tick all that apply." : "What is wrong with it? Tick all that apply.",
					ExampleReasons.Menu(good),
					cancellationToken
				).ConfigureAwait(false);
				var words = (await ui.AskAsync("In your own words, what should this search return? Enter to skip:", "", cancellationToken).ConfigureAwait(
					false
				)).Trim();
				(intent, firstPlace) = ExampleReasons.Compose(good, ticked, words);

				// 4. the best result, asked only of a good page. A bad page needs no pick: the reasons say what is wrong
				if (good && looked is not null)
				{
					var chosen = await ui.ExploreAsync(
						new ExplorerRequest(
							$"Which is the best result for \"{query}\"?",
							null,
							(text, size, _) => SearchFor(text, size),
							ExamplePageSize,
							ExamplePool,
							ExampleMaxPool,
							PickMode: true,
							Query: query
						),
						cancellationToken
					).ConfigureAwait(false);
					id = chosen?.Picked is { } best ? config.Normalizer.Normalize(best.Id) : null;
				}
				else if (good)
					id = await PickDocumentAsync(
						ui,
						kind,
						query,
						hits,
						size => SearchFor(query, size),
						usePrefix,
						target as IDocLookup,
						config,
						cancellationToken,
						good
					).ConfigureAwait(false);
			}

			if (id is null && intent is null)
				continue;
			picks.Add(new ExamplePick(query, id, intent, id is not null && firstPlace, good ? "good" : "bad"));
		}

		return picks;
	}

	/// <summary>Shows the hits ten at a time and asks which one is right. Returns its id, or null when the person has no preference.</summary>
	private static async Task<string?> PickDocumentAsync(
		IUi ui,
		string kind,
		string query,
		IReadOnlyList<Hit> hits,
		Func<int, Task<IReadOnlyList<Hit>>> search,
		bool prefix,
		IDocLookup? lookup,
		JudyConfig config,
		CancellationToken cancellationToken,
		bool good = true,
		bool browseOnly = false
	)
	{
		var pool = ExamplePool;
		var exhausted = hits.Count < pool;
		var page = 0;
		if (hits.Count == 0 && browseOnly)
		{
			ui.Warn(
				$"Nothing came back for \"{query}\" ({kind}). " +
					(prefix ? "" : "The request matches whole words, so a letter or the start of a word often finds nothing. ") +
					"An empty page is a bad page: say so next."
			);
			return null;
		}

		while (true)
		{
			var pages = Math.Max(1, (hits.Count + ExamplePageSize - 1) / ExamplePageSize);
			var more = !exhausted && page == pages - 1;
			if (hits.Count > 0)
			{
				var from = page * ExamplePageSize;
				var (headers, rows) = ExampleColumns.Build(hits, from, ExamplePageSize, TerminalWidth());
				ui.Table(headers, rows);
			}

			if (browseOnly && pages == 1 && !more)
				return null;
			var paging = pages > 1 || more ? $"n or p for another page ({page + 1} of {pages}{(more ? "+" : "")}), " : "";
			var prompt = browseOnly
				? $"Type {paging}or press Enter when you have seen enough:"
				: hits.Count == 0
					? $"The id of a document that should come back for \"{query}\", or Enter for none:"
					: $"{(good ? "Which is the best result" : "Is there one that should be on top")} for \"{query}\"? A number, id <value> for another document, {paging}or Enter for none:";
			var answer = (await ui.AskAsync(prompt, "", cancellationToken).ConfigureAwait(false)).Trim();
			if (answer.Length == 0)
				return null;
			if (browseOnly && !answer.Equals("n", StringComparison.OrdinalIgnoreCase) && !answer.Equals("p", StringComparison.OrdinalIgnoreCase))
			{
				ui.Warn("Type n or p, or press Enter.");
				continue;
			}
			if (hits.Count > 0 && answer.Equals("n", StringComparison.OrdinalIgnoreCase))
			{
				if (more)
				{
					// the last page of what was fetched: ask for more, up to a cap, and say so when there is no more
					pool = Math.Min(ExampleMaxPool, pool * 3);
					var bigger = await search(pool).ConfigureAwait(false);
					exhausted = bigger.Count < pool || pool >= ExampleMaxPool;
					if (bigger.Count > hits.Count)
					{
						hits = bigger;
						page++;
					}
					else
						ui.Say("That is every match. Use id <value> for a document that is not listed.");
					continue;
				}

				page = Math.Min(pages - 1, page + 1);
				continue;
			}

			if (hits.Count > 0 && answer.Equals("p", StringComparison.OrdinalIgnoreCase))
			{
				page = Math.Max(0, page - 1);
				continue;
			}

			if (int.TryParse(answer, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= hits.Count)
				return config.Normalizer.Normalize(hits[number - 1].Id);
			// "id 98" names a document. A bare answer that is not a row may still be an id, so it is looked up before it is refused
			var explicitId = answer.StartsWith("id ", StringComparison.OrdinalIgnoreCase);
			var named = explicitId ? answer[3..].Trim() : answer.Any(char.IsWhiteSpace) ? "" : answer;
			if (named.Length == 0)
			{
				ui.Warn("Type a row number, id <value>, n or p, or press Enter.");
				continue;
			}

			var normalized = config.Normalizer.Normalize(named);
			if (lookup is not null)
			{
				var found = await lookup.LookupAsync([normalized], cancellationToken).ConfigureAwait(false);
				if (!found.Any(h => config.Normalizer.Normalize(h.Id) == normalized))
				{
					ui.Warn(
						explicitId || hits.Count == 0
							? $"No document has the id {named}. Check the {config.Docs.Id} field."
							: "Type a row number, id <value>, n or p, or press Enter."
					);
					continue;
				}
			}

			return normalized;
		}
	}

	private static int TerminalWidth()
	{
		try
		{
			return Console.IsOutputRedirected ? 100 : Math.Clamp(Console.WindowWidth, 60, 200);
		}
		catch (IOException)
		{
			return 100;
		}
	}

	/// <summary>Writes the picks into the set as queries rated 3, with the reason as intent and the tag <c>bootstrap</c>. Creates the set when there is none.</summary>
	internal async Task<bool> WriteExamplesAsync(IUi ui, IReadOnlyList<ExamplePick> picks, string folder, CancellationToken cancellationToken)
	{
		var state = GuideState.Load(folder);
		var set = state.Index is { Length: > 0 } i ? Importers.FileStem(i) : "queries";
		var path = Path.Combine(folder, set + ".judgements.yaml");
		if (!File.Exists(path))
			Write(path, new JudgementSet { Name = set, K = 10, Queries = [] }.ToYaml());
		var written = 0;
		foreach (var pick in picks)
		{
			if (
				await AddAsync(
					pick.Query,
					path,
					pick.Id is null ? null : [pick.Id],
					null,
					Path.Combine(folder, "judy.yaml"),
					null,
					5,
					true,
					cancellationToken,
					pick.Why,
					pick.First,
					pick.Verdict is null ? ["bootstrap"] : ["bootstrap", "page-" + pick.Verdict]
				).ConfigureAwait(false) == ExitCode.Ok
			)
				written++;
		}

		if (written > 0)
			ui.Say(
				$"Recorded {written} of your examples in {Relative(path)}, tagged bootstrap. They anchor the scores. They are also the searches you had in mind, " +
					"so add queries from elsewhere (a search log, or a model) before you trust a number."
			);
		return written > 0;
	}

	private async Task<bool> GuideQueriesFromSourceAsync(IUi ui, string folder, CancellationToken cancellationToken)
	{
		var state = GuideState.Load(folder);
		ui.Say("A query is something a person types. I need some, so I can tell whether a change helps.");
		var pick = await ui.ChooseAsync(
			"Where do the first queries come from?",
			[
				new Choice(
					"a model writes them",
					"The judge model writes queries from a sample of your documents. Fast, a little artificial. I show the cost first."
				),
				new Choice("my search log", "Real queries from a file, one per line or a CSV. The best source."),
				new Choice("I type them", "You enter a few. Slow, and exactly what you care about."),
			],
			0,
			cancellationToken
		).ConfigureAwait(false);
		var set = state.Index is { Length: > 0 } i ? Importers.FileStem(i) : "queries";
		switch (pick)
		{
			case 0:
				{
					var index = state.Index ?? await ui.AskAsync("Which index?", null, cancellationToken).ConfigureAwait(false);
					await SynthesizeAsync(
						null,
						"_id",
						null,
						null,
						2,
						15,
						set,
						Path.Combine(folder, set + ".judgements.yaml"),
						null,
						null,
						Path.Combine(folder, "judy.yaml"),
						10,
						true,
						4,
						cancellationToken,
						index,
						"live"
					).ConfigureAwait(false);
					if (!await ui.ConfirmAsync(CallsQuestion(folder), true, cancellationToken, spends: true).ConfigureAwait(false))
						return false;
					return await SynthesizeAsync(
						null,
						"_id",
						null,
						null,
						2,
						15,
						set,
						Path.Combine(folder, set + ".judgements.yaml"),
						null,
						null,
						Path.Combine(folder, "judy.yaml"),
						10,
						false,
						4,
						cancellationToken,
						index,
						"live"
					).ConfigureAwait(false) == ExitCode.Ok;
				}
			case 1:
				{
					var log = await ui.AskAsync("The path of your search log:", null, cancellationToken).ConfigureAwait(false);
					return !string.IsNullOrWhiteSpace(log) && ImportQueries(
						log,
						set,
						Path.Combine(folder, set + ".judgements.yaml"),
						200,
						1,
						10,
						false
					) == ExitCode.Ok;
				}
			default:
				{
					var path = Path.Combine(folder, set + ".judgements.yaml");
					if (!File.Exists(path))
						Write(path, new JudgementSet { Name = set, K = 10, Queries = [] }.ToYaml());
					var added = 0;
					while (true)
					{
						var q = await ui.AskAsync(
							added == 0 ? "A query, as a user types it:" : "Another query, or press Enter to stop:",
							"",
							cancellationToken
						).ConfigureAwait(false);
						if (string.IsNullOrWhiteSpace(q))
							break;
						if (
							await AddAsync(q, path, null, null, Path.Combine(folder, "judy.yaml"), null, 5, false, cancellationToken).ConfigureAwait(
								false
							) == ExitCode.Ok
						)
							added++;
					}

					return added > 0;
				}
		}
	}

	// ------------------------------------------------------------ judge and review

	internal async Task<bool> GuideJudgeAsync(IUi ui, string folder, TextReader input, CancellationToken cancellationToken)
	{
		var config = Path.Combine(folder, "judy.yaml");
		foreach (var file in Directory.GetFiles(folder, "*.judgements.yaml").Order(StringComparer.Ordinal))
		{
			var cache = JudgeCache.Load(JudgeCache.PathFor(file));
			var pending = cache.Entries.Count(e => e.Status == LabelStatus.Pending);
			if (pending == 0)
			{
				ui.Panel("What grading is", GradingExplanation + "\nSet: " + Relative(file));
				await JudgePooledAsync(file, [], config, null, null, 500, true, 4, cancellationToken).ConfigureAwait(false);
				if (!await ui.ConfirmAsync(CallsQuestion(folder), true, cancellationToken, spends: true).ConfigureAwait(false))
					return false;
				if (await JudgePooledAsync(file, [], config, null, null, 500, false, 4, cancellationToken).ConfigureAwait(false) != ExitCode.Ok)
					return false;
				pending = JudgeCache.Load(JudgeCache.PathFor(file)).Entries.Count(e => e.Status == LabelStatus.Pending);
			}

			if (pending > 0)
				if (!await GuideReviewAsync(ui, file, config, input, pending, cancellationToken).ConfigureAwait(false))
					return false;
		}

		return true;
	}

	/// <summary>Above this many waiting grades, the guide offers to check a sample instead of every grade.</summary>
	internal const int CalibrateAbove = 30;

	/// <summary>How many grades to check so that each grade the model gave can reach the number calibration needs (and a little more).</summary>
	internal static int SampleSize(IEnumerable<LlmLabel> pending)
	{
		var list = pending.ToList();
		return Math.Min(list.Count, (Calibration.MinReviewed + 2) * list.Select(l => l.Grade).Distinct().Count());
	}

	/// <summary>
	/// The person's part of grading. With many grades waiting it checks a sample first and measures how often the person agrees with the model,
	/// per grade; the grades the person agreed with often enough are approved in bulk on a yes, and only the rest are read one by one.
	/// </summary>
	private async Task<bool> GuideReviewAsync(IUi ui, string file, string config, TextReader input, int pending, CancellationToken cancellationToken)
	{
		if (pending > CalibrateAbove)
		{
			var sample = SampleSize(JudgeCache.Load(JudgeCache.PathFor(file)).Entries.Where(e => e.Status == LabelStatus.Pending));
			ui.Panel(
				$"{pending} grades wait for you. Check a sample, not all of them",
				$"You check {sample} grades, one key each: a if the model is right, r if it is wrong.\n" +
					$"judy measures how often you agree, for each grade the model gave. For a grade you agree with at least {Calibration.TrustedRate * 100:0}% of the time (over {Calibration.MinReviewed} or more checked), it offers to approve the rest of that grade at once.\n" +
					"You read only the grades the model gets wrong too often. Nothing is approved without your yes."
			);
			if (await ui.ConfirmAsync($"Check a sample of {sample} grades?", true, cancellationToken).ConfigureAwait(false))
			{
				Calibrate(file, sample, input, report: false);
				var cache = JudgeCache.Load(JudgeCache.PathFor(file));
				var agreement = Calibration.Agreement(cache.Entries.Where(e => cache.Current(e.QueryId, e.DocId) == e));
				ui.Table(
					["the model said", "you agreed", "still waiting", "what now"],
					[
						.. agreement.Select<GradeAgreement, IReadOnlyList<string>>(
							a =>
								[
									$"{a.Grade} ({GradeMeaning(a.Grade)})",
									a.Reviewed == 0 ? "-" : $"{a.Approved} of {a.Reviewed}",
									a.Pending.ToString(CultureInfo.InvariantCulture),
									a.Pending == 0
										? "done"
										: a.Trusted
											? "safe to approve in bulk"
											: a.Reviewed < Calibration.MinReviewed ? "too few checked to say" : "the model is wrong too often: read these",
								]
						),
					]
				);
				foreach (var a in agreement.Where(a => a.Pending > 0 && a.Trusted))
					if (
						await ui.ConfirmAsync(
							$"Approve the other {a.Pending} grade-{a.Grade} ({GradeMeaning(a.Grade)}) grades? You agreed with {a.Approved} of {a.Reviewed}.",
							true,
							cancellationToken,
							spends: true
						).ConfigureAwait(false)
					)
						ApproveGrade(file, a.Grade, force: false);
				pending = JudgeCache.Load(JudgeCache.PathFor(file)).Entries.Count(e => e.Status == LabelStatus.Pending);
			}
		}

		if (pending == 0)
			return true;
		ui.Panel(
			"Your turn: approve the grades",
			$"{pending} grades wait for you. The model only proposes; a grade counts once you approve it.\nFor each: a approves, r rejects, s skips, q stops."
		);
		if (!await ui.ConfirmAsync($"Read the {pending} that are left now?", true, cancellationToken).ConfigureAwait(false))
			return false;
		Review(file, config, input);
		return true;
	}

	// ------------------------------------------------------------ improve

	internal const string GradingExplanation =
		"Grading: for each query, a model rates every page your search returns, from 0 (not relevant) to 3 (a perfect answer).\nYou approve the ratings. Then the score is real, because it knows which pages are right.";

	private async Task<bool> GuideImproveAsync(IUi ui, IElasticDocs docs, string folder, TextReader input, CancellationToken cancellationToken)
	{
		var configPath = Path.Combine(folder, "judy.yaml");
		var config = JudyConfig.Load(configPath);
		var setFiles = Directory.GetFiles(folder, "*.judgements.yaml").Order(StringComparer.Ordinal).ToList();
		var runs = await ui.WorkAsync("Measuring your search", () => RunCellsAsync(config, setFiles, null, 4, cancellationToken)).ConfigureAwait(false);
		var cells = runs.Select(c => c.Cell).ToList();
		foreach (var cell in cells.Where(c => c.Error is not null))
			ui.Warn($"{cell.Set} on {cell.Target}: {cell.Error}");
		var verdict = GuideVerdict.Of(cells);
		var first = cells.Where(c => c.Error is null && c.Metrics.ContainsKey("success@1")).Select(c => c.Metrics["success@1"]).DefaultIfEmpty(0).Average();
		ui.Panel("What I found", verdict.Headline + "\n" + GuideVerdict.Bar(first) + "\n(" + verdict.Scale + ")\n\n" + verdict.Trust);

		switch (verdict.Action)
		{
			case GuideAction.Judge:
				ui.Panel("What grading is", GradingExplanation);
				if (
					!await ui.ConfirmAsync(
						$"Rate the {verdict.UnratedPages} unrated pages now? " + CallsQuestion(folder),
						true,
						cancellationToken,
						spends: true
					).ConfigureAwait(false)
				)
					return false;
				foreach (var file in setFiles)
					if (await JudgePooledAsync(file, [], configPath, null, null, 1000, false, 4, cancellationToken).ConfigureAwait(false) != ExitCode.Ok)
						return false;
				// the grades now wait for the person: the review follows at once
				return await GuideJudgeAsync(ui, folder, input, cancellationToken).ConfigureAwait(false);
			case GuideAction.Review:
				return await GuideJudgeAsync(ui, folder, input, cancellationToken).ConfigureAwait(false);
			default:
				var code = await ImproveAsync(folder, null, configPath, "text", 4, cancellationToken, true).ConfigureAwait(false);
				await GuideAlternativesAsync(ui, docs, folder, cancellationToken).ConfigureAwait(false);
				ui.Hint("run judy guide again after each change: it measures the new state from the files.");
				return code == ExitCode.Ok;
		}
	}

	/// <summary>The general question behind the alternatives. Like the first one, it names nothing of the person's project.</summary>
	internal const string AlternativeQuestion =
		"How do I combine lexical and semantic_text retrieval in one Elasticsearch search request, and when does it help?";

	internal const string AlternativesSystem =
		"You write alternative Elasticsearch search request bodies as Query DSL JSON. Keep the placeholders {{query}} and {{size}} and any {{params.NAME}} as in the current request. Use only fields the current request already uses or the person's brief names. Reply with a JSON array of at most three objects {\"name\": a short slug, \"rationale\": one sentence, \"template\": the request as a JSON object}. No prose.";

	internal const string TurbopufferAlternativesSystem =
		"You write alternative Turbopuffer query bodies as JSON. Keep the placeholders {{query}} and {{size}} and any {{params.NAME}} as in the current request. Use only attributes the current request already uses or the person's brief names. Each body has a rank_by expression (BM25, ANN with Embed, Sum, Max, Product), or queries with rerank_by RRF for a hybrid request. A BM25 clause can take a fourth element {\"last_as_prefix\": true} to match the last query token as a prefix, which helps queries typed halfway. Reply with a JSON array of at most three objects {\"name\": a short slug, \"rationale\": one sentence, \"template\": the request as a JSON object}. No prose.";

	/// <summary>
	/// For a project that already measures: asks the Elastic docs for other ways to write the request, writes each to
	/// <c>queries/alternatives/NAME.json</c>, runs it on the rated queries beside the current request, and adopts one only when the person says yes
	/// and it is better on the queries the model did not see.
	/// </summary>
	internal async Task GuideAlternativesAsync(IUi ui, IElasticDocs docs, string folder, CancellationToken cancellationToken)
	{
		var state = GuideState.Load(folder);
		var configPath = Path.Combine(folder, "judy.yaml");
		var config = JudyConfig.Load(configPath);
		var targetConfig = config.Targets.Values.FirstOrDefault(t => t.Kind == "dsl") ?? config.Targets.Values.FirstOrDefault(t => t.Kind == "tpuf");
		var setFile = Directory.GetFiles(folder, "*.judgements.yaml").Order(StringComparer.Ordinal).FirstOrDefault();
		if (targetConfig is null || setFile is null)
		{
			ui.Hint("alternatives need a Query DSL or a Turbopuffer target. For a builder target, judy suggest tries variants of its request.");
			return;
		}

		var turbopuffer = targetConfig.Kind == "tpuf";

		ui.Panel(
			"Try other ways to write your request?",
			"Why: your score is measured, so another request can be tried, and kept only if it is better on queries it was not tuned on.\n" +
				"How: the judge model proposes up to three alternatives from judy's search recipes. Each is saved in queries/alternatives/ and measured beside your current request.\n" +
				"Nothing is adopted without your yes."
		);
		if (
			!await ui.ConfirmAsync(
				CallsQuestion(folder).Replace("Send those calls", "Ask the judge model for alternatives", StringComparison.Ordinal),
				true,
				cancellationToken,
				spends: true
			).ConfigureAwait(false)
		)
			return;
		// the Elastic docs are about Elasticsearch, so a Turbopuffer request is not sent to them
		var answer = turbopuffer
			? null
			: await ExtraAdviceAsync(
				ui,
				docs,
				folder,
				state,
				"Add advice from the Elastic docs?",
				AlternativeQuestion,
				"The recipes are judy's own. The Elastic docs can add current advice. Optional.",
				cancellationToken
			).ConfigureAwait(false);
		var current = Factories.TemplateOf(config, targetConfig)!;
		IReadOnlyList<Variant> proposed;
		try
		{
			var chat = _createChat(config, null, null, 8192);
			var reply = await ui.WorkAsync(
				"Writing alternatives",
				() => chat.CompleteAsync(
					turbopuffer ? TurbopufferAlternativesSystem : AlternativesSystem,
					DraftPrompt(state.Brief, current, answer),
					cancellationToken
				)
			).ConfigureAwait(false);
			proposed = Suggester.Parse(reply, targetConfig.Kind, current, out var rejected);
			foreach (var why in rejected)
				ui.Warn("dropped: " + why);
		}
		catch (Exception e) when (e is FormatException or HttpRequestException or InvalidOperationException or JudgeTruncatedException or SuggestFormatException)
		{
			ui.Warn("I could not get alternatives (" + e.Message + "). Your current request stays as it is.");
			return;
		}

		if (proposed.Count == 0)
		{
			ui.Say("None of the alternatives could run, so there is nothing to measure.");
			return;
		}

		var set = JudgementSet.Load(setFile);
		var cache = JudgeCache.Load(JudgeCache.PathFor(setFile));
		await using var target = _createTarget(config, targetConfig);
		var baseline = await ui.WorkAsync(
			"Measuring the current request",
			() => ExecuteOnAsync(config, set, cache, target, targetConfig.Params, "all", null, 4, cancellationToken)
		).ConfigureAwait(false);
		var metric = DefaultMetric(baseline.Data);
		var (train, held) = HoldoutSplit.Split(set.Queries.Select(q => q.Id), 0.3);
		Directory.CreateDirectory(Path.Combine(folder, "queries", "alternatives"));
		List<IReadOnlyList<string>> rows = [];
		List<(Variant Variant, string File)> better = [];
		foreach (var variant in proposed)
		{
			var file = Path.Combine(folder, "queries", "alternatives", variant.Name + ".json");
			Write(file, variant.Template + "\n");
			await using var candidate = _createVariant(config, targetConfig, targetConfig.Name + "+" + variant.Name, variant.Template);
			var run = await ui.WorkAsync(
				$"Measuring {variant.Name}",
				() => ExecuteOnAsync(config, set, cache, candidate, targetConfig.Params, "all", null, 4, cancellationToken)
			).ConfigureAwait(false);
			if (run.Data.Errors > 0)
			{
				rows.Add([variant.Name, "failed", "failed", $"{run.Data.Errors} queries errored"]);
				continue;
			}

			var onTrain = Comparison.Compute(baseline.Data.Only(train), run.Data.Only(train), metric);
			var onHeld = held.Count == 0 ? null : Comparison.Compute(baseline.Data.Only(held), run.Data.Only(held), metric);
			var verdict = Verdict(onTrain, onHeld);
			rows.Add([variant.Name, Describe(onTrain), onHeld is null ? "-" : Describe(onHeld), verdict]);
			if (verdict == "better on both")
				better.Add((variant, file));
		}

		ui.Say($"{metric} of the current request: {Percent(baseline.Data.Scorecard.GetValueOrDefault(metric))}. Each alternative is in queries/alternatives/.");
		ui.Table(["alternative", "seen queries", "held-out queries", "verdict"], rows);
		foreach (var (variant, file) in better)
		{
			if (!await ui.ConfirmAsync($"Adopt {variant.Name}? {variant.Rationale}", true, cancellationToken, spends: true).ConfigureAwait(false))
				continue;
			var templatePath = config.ResolvePath(targetConfig.Settings["file"].AsString("file")!);
			File.Copy(templatePath, templatePath + ".before-" + variant.Name, true);
			Write(templatePath, variant.Template + "\n");
			var journal = Path.Combine(folder, ".judy", "journal.md");
			Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
			File.AppendAllText(
				journal,
				$"\n## Adopted {variant.Name} {(turbopuffer ? "from the judge model" : "from the Elastic docs")}\n\n{variant.Rationale}\n\nCopied {Relative(file)} over {Relative(templatePath)}; the previous request is {Relative(templatePath)}.before-{variant.Name}.\n"
			);
			ui.Say($"{Relative(templatePath)} now holds {variant.Name}. The old request is kept beside it.");
			break;
		}

		if (better.Count == 0)
			ui.Say("No alternative is better on the held-out queries, so your current request stays. That is a result too.");
	}

	internal static string Percent(double value) => value.ToString("0.000", CultureInfo.InvariantCulture);
}
