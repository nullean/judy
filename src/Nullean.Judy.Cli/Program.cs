using Nullean.Argh;
using Nullean.Judy.Cli;

var app = new ArghApp();
app.Map<JudyCommands>();
app.MapNamespace<ImportCommands>("import");
app.MapNamespace<ExportCommands>("export");

return await app.RunAsync(args);

namespace Nullean.Judy.Cli
{
	/// <summary>
	/// judy: search relevance judgements, metrics and LLM judging. Exit codes: 0 ok, 1 a gate was breached or a comparison
	/// regressed, 2 usage or an invalid file, 3 an IO error or failed searches.
	/// </summary>
	internal sealed class JudyCommands
	{
		/// <summary>Print the version of judy.</summary>
		public static int Version() => Version(Console.Out);

		internal static int Version(TextWriter output)
		{
			var version = typeof(JudyCommands)
				.Assembly
				.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
				.OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
				.FirstOrDefault()?.InformationalVersion ?? "unknown";
			output.WriteLine($"{JudyInfo.CommandName} {version}");
			return 0;
		}

		/// <summary>
		/// Run a judgement set against a target and print the scorecard. Writes {set}.{target}.results.yaml next to the set,
		/// and the search requests judy could see to {set}.{target}.requests.jsonl. Exit 1 when a gate is breached, 3 when
		/// searches failed.
		/// </summary>
		/// <param name="set">The judgement set, *.judgements.yaml.</param>
		/// <param name="target">The target from judy.yaml, optionally with parameter overrides: name or name:key=value,key=value.</param>
		/// <param name="config">The configuration file. Defaults to judy.yaml in the current folder.</param>
		/// <param name="output">The folder for the results file. Defaults to the set's folder.</param>
		/// <param name="format">text (the default), md or json.</param>
		/// <param name="labels">all (the default) counts LLM labels from the cache where no human rating exists; human ignores them.</param>
		/// <param name="k">The depth, overriding the set's.</param>
		/// <param name="concurrency">How many queries run at once.</param>
		/// <param name="noExplain">Leave out the plain-words reading that follows the numbers.</param>
		/// <param name="tag">Only run queries with this tag (repeatable; !tag leaves them out). Also words:1, words:2 and words:3+. A filtered run writes {set}.{target}.partial.results.yaml and checks no gates.</param>
		/// <param name="query">Only run these query ids (repeatable).</param>
		/// <param name="failed">Only run the queries that failed in this results file: an error, a missed required rank, or no relevant result.</param>
		public static async Task<int> Run(
			[Argument] string set,
			string target,
			string? config = null,
			string? output = null,
			string format = "text",
			string labels = "all",
			int? k = null,
			int concurrency = 4,
			bool noExplain = false,
			string[]? tag = null,
			string[]? query = null,
			string? failed = null
		) =>
			await Cli()
				.RunAsync(set, target, config, output, format, labels, k, concurrency, CancellationToken.None, !noExplain, tag, query, failed)
				.ConfigureAwait(false);

		/// <summary>
		/// Check the answers a system recorded for a judgement set. Two checks need no model: the share of each query's relevant documents
		/// that was in the context sent to the model (recall), and whether every cited document was in the context (citations). An LLM grader
		/// checks each must_include fact (facts), each must_not claim (clean) and the declining of a query with answerable: false (abstain). It sees
		/// only the answer and one fact or claim, or the question and the answer, never the context, the ranks or the scores. Verdicts are cached in
		/// {set}.grades.yaml and an answer that did not change is not graded again. Writes {set}.{target}.grade.results.yaml. Exit 1 when a gate on an
		/// answer metric is breached, 3 when an answer is missing, generation failed or a grading call failed. Gates on ranking metrics are not checked here.
		/// </summary>
		/// <param name="set">The judgement set, *.judgements.yaml.</param>
		/// <param name="answers">The answers file, {set}.{target}.answers.yaml. Optional when exactly one sits beside the set.</param>
		/// <param name="config">The configuration file, for docs.normalize and the grader. Defaults to judy.yaml in the current folder when it exists.</param>
		/// <param name="output">The folder for the results file. Defaults to the set's folder.</param>
		/// <param name="format">text (the default), md or json.</param>
		/// <param name="tag">Only grade queries with this tag (repeatable; !tag leaves them out). Also words:1, words:2 and words:3+. A filtered run writes {set}.{target}.partial.grade.results.yaml and checks no gates.</param>
		/// <param name="query">Only grade these query ids (repeatable).</param>
		/// <param name="noLlm">Compute only the checks that need no model. No model call, and no gates on facts, clean or abstain.</param>
		/// <param name="dryRun">Say how many facts, claims and questions need a grade and how many calls that takes, and send nothing.</param>
		/// <param name="maxCalls">The most model calls to make.</param>
		/// <param name="provider">anthropic, openai or eis, overriding the grade: section (or judge:) of the configuration.</param>
		/// <param name="model">The grader model, overriding the configuration. Use a model other than the one that wrote the answers.</param>
		/// <param name="concurrency">How many queries are graded at once (at most 4).</param>
		public static async Task<int> Grade(
			[Argument] string set,
			string? answers = null,
			string? config = null,
			string? output = null,
			string format = "text",
			string[]? tag = null,
			string[]? query = null,
			bool noLlm = false,
			bool dryRun = false,
			int maxCalls = 200,
			string? provider = null,
			string? model = null,
			int concurrency = 4
		) =>
			await Cli()
				.GradeAsync(set, answers, config, output, format, tag, query, noLlm, dryRun, maxCalls, provider, model, concurrency, CancellationToken.None)
				.ConfigureAwait(false);

		/// <summary>
		/// Compare a baseline with a candidate, per query: the mean, wins and losses, the most improved and regressed queries,
		/// and a paired randomization test. Each side is a results file, or a target to run now (which needs --set).
		/// </summary>
		/// <param name="baseline">A results file, or a target name.</param>
		/// <param name="candidate">A results file, or a target name (name:key=value runs it with a parameter changed).</param>
		/// <param name="set">The judgement set, needed when a side is a target.</param>
		/// <param name="config">The configuration file. Defaults to judy.yaml in the current folder.</param>
		/// <param name="metric">The metric to compare, such as ndcg@10. Defaults to the baseline's nDCG.</param>
		/// <param name="labels">all (the default) or human, for sides that are run now.</param>
		/// <param name="maxRegression">Exit 1 when the candidate's mean is lower than the baseline's by more than this.</param>
		/// <param name="format">text (the default), md or json.</param>
		/// <param name="concurrency">How many queries run at once.</param>
		/// <param name="noExplain">Leave out the plain-words reading that follows the numbers.</param>
		/// <param name="tag">Only run queries with this tag on a side that runs now (repeatable; !tag leaves them out).</param>
		/// <param name="query">Only run these query ids on a side that runs now (repeatable).</param>
		/// <param name="failed">Only run the queries that failed in this results file on a side that runs now.</param>
		public static async Task<int> Compare(
			[Argument] string baseline,
			[Argument] string candidate,
			string? set = null,
			string? config = null,
			string? metric = null,
			string labels = "all",
			double? maxRegression = null,
			string format = "text",
			int concurrency = 4,
			bool noExplain = false,
			string[]? tag = null,
			string[]? query = null,
			string? failed = null
		) =>
			await Cli()
				.CompareAsync(
					set,
					baseline,
					candidate,
					config,
					metric,
					labels,
					maxRegression,
					format,
					concurrency,
					CancellationToken.None,
					!noExplain,
					tag,
					query,
					failed
				)
				.ConfigureAwait(false);

		/// <summary>
		/// Compare retrieval modes query by query. Pass two or more targets that each retrieve one way (lexical, semantic, hybrid) and
		/// optionally a router (a builder that picks per query, for example semantic only above two words). Reports each mode, the
		/// oracle that takes the best mode for every query, the breakdown by query length, and how often the router chose wrongly.
		/// </summary>
		/// <param name="set">The judgement set.</param>
		/// <param name="target">A target that retrieves one way (repeat for each mode).</param>
		/// <param name="router">A target that chooses its mode per query.</param>
		/// <param name="config">The configuration file. Defaults to judy.yaml in the current folder.</param>
		/// <param name="metric">The metric to compare. Defaults to nDCG.</param>
		/// <param name="labels">all (the default) or human.</param>
		/// <param name="format">text (the default) or json.</param>
		/// <param name="concurrency">How many queries run at once.</param>
		/// <param name="noExplain">Leave out the plain-words reading that follows the numbers.</param>
		public static async Task<int> Modes(
			[Argument] string set,
			string[]? target = null,
			string? router = null,
			string? config = null,
			string? metric = null,
			string labels = "all",
			string format = "text",
			int concurrency = 4,
			bool noExplain = false
		) => await Cli().ModesAsync(set, target, router, config, metric, labels, format, concurrency, CancellationToken.None, !noExplain).ConfigureAwait(false);

		/// <summary>
		/// Have the LLM label the unjudged documents a target returns, and record them in {set}.llm.yaml. The model sees the
		/// query, the intent and the document text, never the search request, scores or ranks.
		/// </summary>
		/// <param name="set">The judgement set.</param>
		/// <param name="target">The target to search with. Repeat it to pool several targets: the model labels the union of their results, once.</param>
		/// <param name="pool">Pool every target in the configuration (those with a name, not a pattern).</param>
		/// <param name="config">The configuration file. Defaults to judy.yaml in the current folder.</param>
		/// <param name="provider">anthropic, openai or eis, overriding the configuration.</param>
		/// <param name="model">The model, overriding the configuration.</param>
		/// <param name="maxCalls">The most model calls to make.</param>
		/// <param name="dryRun">Say how many documents and calls it would take, and send nothing.</param>
		/// <param name="concurrency">How many queries run at once.</param>
		/// <param name="tag">Only judge queries with this tag (repeatable; !tag leaves them out).</param>
		/// <param name="query">Only judge these query ids (repeatable).</param>
		/// <param name="failed">Only judge the queries that failed in this results file.</param>
		public static async Task<int> Judge(
			[Argument] string set,
			string[]? target = null,
			bool pool = false,
			string? config = null,
			string? provider = null,
			string? model = null,
			int maxCalls = 200,
			bool dryRun = false,
			int concurrency = 4,
			string[]? tag = null,
			string[]? query = null,
			string? failed = null
		) =>
			await Cli()
				.JudgePooledAsync(
					set,
					pool ? [] : target ?? throw new FormatException("--target is required, or pass --pool."),
					config,
					provider,
					model,
					maxCalls,
					dryRun,
					concurrency,
					CancellationToken.None,
					tag,
					query,
					failed
				)
				.ConfigureAwait(false);

		/// <summary>
		/// Sort the queries that miss into buckets (stale, pending review, unjudged above, not retrieved, ranked low) and print the commands
		/// to run next. It runs the set against the target and sends no model call, so run it first, before judge or diagnose.
		/// </summary>
		/// <param name="set">The judgement set.</param>
		/// <param name="target">The target to run.</param>
		/// <param name="config">The configuration file. Defaults to judy.yaml in the current folder.</param>
		/// <param name="format">text (the default) or json.</param>
		/// <param name="maxListed">How many queries to list per bucket in the text.</param>
		/// <param name="concurrency">How many queries run at once.</param>
		public static async Task<int> Triage(
			[Argument] string set,
			string target,
			string? config = null,
			string format = "text",
			int maxListed = 5,
			int concurrency = 4
		) => await Cli().TriageAsync(set, target, config, format, maxListed, concurrency, CancellationToken.None).ConfigureAwait(false);

		/// <summary>
		/// Measure how closely a target's approximate vector search matches exact search (recall). It samples vectors stored in the index, so
		/// it describes the index and not the queries of a judgement set. Today it works on tpuf targets whose namespace has a vector attribute.
		/// </summary>
		/// <param name="target">The target to measure.</param>
		/// <param name="config">The configuration file. Defaults to judy.yaml in the current folder.</param>
		/// <param name="searches">How many stored vectors to search with.</param>
		/// <param name="topK">How many neighbours each search asks for.</param>
		public static async Task<int> Recall([Argument] string target, string? config = null, int searches = 25, int topK = 10) =>
			await Cli().RecallAsync(target, config, searches, topK, CancellationToken.None).ConfigureAwait(false);

		/// <summary>
		/// Show every judgement set in a folder against the targets that apply to it as one matrix (success@1, a metric, the unjudged
		/// share, the misses by cause), then the health lines: what makes the numbers untrustworthy, each with the command that fixes it.
		/// Sends no model call. Start here when you do not know which set to look at.
		/// </summary>
		/// <param name="directory">The folder with the *.judgements.yaml files. Defaults to the folder of the configuration file.</param>
		/// <param name="target">Run these targets instead of the ones each set's gates name (repeatable).</param>
		/// <param name="config">The configuration file. Defaults to judy.yaml in the current folder.</param>
		/// <param name="metric">The metric to show beside success@1.</param>
		/// <param name="format">text (the default) or json.</param>
		/// <param name="concurrency">How many queries run at once.</param>
		public static async Task<int> Status(
			[Argument] string? directory = null,
			string[]? target = null,
			string? config = null,
			string metric = "ndcg@10",
			string format = "text",
			int concurrency = 4
		) => await Cli().StatusAsync(directory, target, config, metric, format, concurrency, CancellationToken.None).ConfigureAwait(false);

		/// <summary>
		/// Group the real misses of every set and target into issues, the costliest first. A miss is real when it is not stale, pending
		/// review or hiding behind unrated pages. Groups are by cause (not retrieved, ranked low) and by how the query is written (names,
		/// questions, one word...). Each issue ends with the diagnose command for its worst cell. No model call.
		/// </summary>
		/// <param name="directory">The folder with the *.judgements.yaml files. Defaults to the folder of the configuration file.</param>
		/// <param name="target">Run these targets instead of the ones each set's gates name (repeatable).</param>
		/// <param name="config">The configuration file. Defaults to judy.yaml in the current folder.</param>
		/// <param name="format">text (the default) or json.</param>
		/// <param name="maxIssues">How many issues to list in the text.</param>
		/// <param name="concurrency">How many queries run at once.</param>
		public static async Task<int> Issues(
			[Argument] string? directory = null,
			string[]? target = null,
			string? config = null,
			string format = "text",
			int maxIssues = 8,
			int concurrency = 4
		) => await Cli().IssuesAsync(directory, target, config, format, maxIssues, concurrency, CancellationToken.None).ConfigureAwait(false);

		/// <summary>
		/// Try the values a target declares for each of its knobs (knobs: {name: [values]} under the target, read by the builder as
		/// parameters), one knob at a time on the training queries, and report which value is also better on held-out queries.
		/// It needs no model and changes nothing: the output is a proposal, to be checked with judy experiment.
		/// </summary>
		/// <param name="set">The judgement set.</param>
		/// <param name="target">The target to tune.</param>
		/// <param name="config">The configuration file. Defaults to judy.yaml in the current folder.</param>
		/// <param name="knob">Tune only these knobs (repeatable). Defaults to every declared knob.</param>
		/// <param name="holdout">The share of queries held out to check a value on.</param>
		/// <param name="metric">The metric to improve. Defaults to the first ndcg.</param>
		/// <param name="concurrency">How many queries run at once.</param>
		/// <param name="schema">Tune index settings (schema_knobs: under the target) instead of request parameters. Each value is scored on a branch of the index, and the live index is not changed.</param>
		/// <param name="dryRun">With --schema, print the branches it would make and change nothing.</param>
		/// <param name="apply">With --schema, write the settings that held on the held-out queries to the live index.</param>
		/// <param name="settleSeconds">With --schema, how long to wait for a branch to rebuild its index.</param>
		public static async Task<int> Tune(
			[Argument] string set,
			string target,
			string? config = null,
			string[]? knob = null,
			double holdout = 0.3,
			string? metric = null,
			int concurrency = 4,
			bool schema = false,
			bool dryRun = false,
			bool apply = false,
			int settleSeconds = 180
		) =>
			await Cli()
				.TuneAsync(set, target, config, knob, holdout, metric, concurrency, CancellationToken.None, schema, dryRun, apply, settleSeconds)
				.ConfigureAwait(false);

		/// <summary>
		/// Print the plan an expert would follow: settle what makes the numbers untrustworthy (judge, review), find the biggest group of
		/// real misses, diagnose it, tune or change, then try the change with judy experiment. Each step says whether it costs model calls
		/// or needs a person. It runs the sets to read the state, runs none of the steps and calls no model.
		/// </summary>
		/// <param name="directory">The folder with the *.judgements.yaml files. Defaults to the folder of the configuration file.</param>
		/// <param name="target">Run these targets instead of the ones each set's gates name (repeatable).</param>
		/// <param name="config">The configuration file. Defaults to judy.yaml in the current folder.</param>
		/// <param name="format">text (the default) or json.</param>
		/// <param name="concurrency">How many queries run at once.</param>
		/// <param name="run">After printing the plan, run the free steps at its start (searches only, no model call) and stop at the first step that spends money, needs a person or has a placeholder.</param>
		public static async Task<int> Improve(
			[Argument] string? directory = null,
			string[]? target = null,
			string? config = null,
			string format = "text",
			int concurrency = 4,
			bool run = false
		) => await Cli().ImproveAsync(directory, target, config, format, concurrency, CancellationToken.None, run).ConfigureAwait(false);

		/// <summary>
		/// Add one query to a judgement set. Name the right pages with --match and judy checks each id against the index, then writes the
		/// query with those pages rated 3. Leave --match out when you do not know the page: judy writes the query unrated, searches every
		/// target for it and lists the pooled results with each target's rank, to pick from or to have a model grade. The file is
		/// extended as text, so its comments stay. No model call.
		/// </summary>
		/// <param name="query">The query, as a user types it.</param>
		/// <param name="set">The judgement set: a file, or its name without .judgements.yaml.</param>
		/// <param name="match">The id of a page that answers it (repeatable). Checked against the index before anything is written.</param>
		/// <param name="id">The query's id. Defaults to the query text.</param>
		/// <param name="config">The configuration file. Defaults to judy.yaml in the current folder.</param>
		/// <param name="target">With no --match: the targets to search (repeatable). Defaults to the ones the set's gates name, else all.</param>
		/// <param name="pool">With no --match: how many results of each target to list.</param>
		/// <param name="noCheck">Add the ids without looking them up.</param>
		/// <param name="why">With --match: why that page is right, in a sentence. It becomes the query's intent, which the LLM judge reads for every page it grades for this query.</param>
		/// <param name="first">With --match: the page must be the first result. It sets the query's required rank to 1.</param>
		/// <param name="create">Start the set when its file does not exist, named after the file.</param>
		public static async Task<int> Add(
			[Argument] string query,
			string set,
			string[]? match = null,
			string? id = null,
			string? config = null,
			string[]? target = null,
			int pool = 5,
			bool noCheck = false,
			string? why = null,
			bool first = false,
			bool create = false
		) => await Cli().AddAsync(query, set, match, id, config, target, pool, noCheck, CancellationToken.None, why, first, null, create).ConfigureAwait(false);

		/// <summary>
		/// Walk from an index to a search you can trust, one step at a time: set up, write queries, have a model rate the pages and approve
		/// them, then improve. Run it again at any time: it reads your files to see where you are, so it also works on a project that is
		/// already set up. It asks before every model call and before it asks the Elastic docs anything.
		/// </summary>
		/// <param name="directory">The project folder. Defaults to the current folder.</param>
		/// <param name="plain">Plain text, one question per line, even at a terminal.</param>
		public static async Task<int> Guide([Argument] string? directory = null, bool plain = false)
		{
			using var http = new HttpClient();
			return await Cli()
				.GuideAsync(
					directory,
					Nullean.Judy.Cli.Ui.UiDetector.Create(plain, Environment.GetEnvironmentVariable),
					new Nullean.Judy.Docs.ElasticDocs(http),
					Console.In,
					CancellationToken.None
				)
				.ConfigureAwait(false);
		}

		/// <summary>
		/// Start from an index: read its mapping and write a starter judy.yaml with a lexical target (and a semantic one when the index has
		/// a semantic_text field), the query templates, and notes on what was assumed. With --queries it also turns a search log into the first set; otherwise see
		/// judy synthesize --index. The url and key stay as env: references, so nothing secret is written.
		/// </summary>
		/// <param name="index">The index, alias or data stream to search.</param>
		/// <param name="url">The cluster URL, as env:NAME or a literal. Defaults to env:ES_URL.</param>
		/// <param name="apiKey">The API key, as env:NAME. Defaults to env:ES_API_KEY.</param>
		/// <param name="clusterName">The name of the cluster in the configuration.</param>
		/// <param name="mappingFile">A saved response of GET {index}/_mapping, instead of asking the cluster.</param>
		/// <param name="directory">Where to write judy.yaml and queries/. Defaults to the current folder.</param>
		/// <param name="force">Replace an existing judy.yaml.</param>
		/// <param name="queries">A search log (see judy import queries) to turn into the first judgement set, named after the index.</param>
		/// <param name="backend">The search engine: elasticsearch (the default) or turbopuffer. For turbopuffer the index is the namespace, the mapping file is a saved GET /v1/namespaces/NAME/metadata response, and the starter has a BM25 target.</param>
		/// <param name="region">For turbopuffer: the region, as env:NAME or a literal such as gcp-us-central1. Defaults to env:TURBOPUFFER_REGION. --url replaces the host, and --api-key defaults to env:TURBOPUFFER_API_KEY.</param>
		public static async Task<int> Init(
			[Argument] string index,
			string? url = null,
			string? apiKey = null,
			string clusterName = "live",
			string? mappingFile = null,
			string? directory = null,
			bool force = false,
			string? queries = null,
			string backend = "elasticsearch",
			string? region = null
		) =>
			await Cli()
				.InitAsync(index, url, apiKey, clusterName, mappingFile, directory, force, CancellationToken.None, queries, false, backend, region)
				.ConfigureAwait(false);

		/// <summary>
		/// The one way to try a change. start runs every set on every target and records it as the baseline; change the search; check
		/// runs everything again, pairs each query with itself and says whether anything got significantly worse or a gate broke; adopt
		/// keeps the change (the new results become the baselines) and reject drops it. Both write .judy/journal.md. No model call.
		/// </summary>
		/// <param name="action">start, check, adopt or reject.</param>
		/// <param name="title">With start: what you are about to change.</param>
		/// <param name="note">With adopt or reject: why, for the journal.</param>
		/// <param name="directory">The folder with the *.judgements.yaml files. Defaults to the folder of the configuration file.</param>
		/// <param name="target">Run these targets instead of the ones each set's gates name (repeatable).</param>
		/// <param name="config">The configuration file. Defaults to judy.yaml in the current folder.</param>
		/// <param name="metric">With start: the metric to compare.</param>
		/// <param name="concurrency">How many queries run at once.</param>
		public static async Task<int> Experiment(
			[Argument] string action,
			[Argument] string? title = null,
			string? note = null,
			string? directory = null,
			string[]? target = null,
			string? config = null,
			string metric = "ndcg@10",
			int concurrency = 4
		) => await Cli().ExperimentAsync(action, title, note, directory, target, config, metric, concurrency, CancellationToken.None).ConfigureAwait(false);

		/// <summary>
		/// Have an LLM say why the worst queries rank their relevant documents badly. Unlike judge, it sees the search request,
		/// what came back and the judged documents that did not (their text is fetched from a dsl target). Writes {set}.{target}.diagnosis.md.
		/// </summary>
		/// <param name="set">The judgement set.</param>
		/// <param name="target">The target to run.</param>
		/// <param name="config">The configuration file. Defaults to judy.yaml in the current folder.</param>
		/// <param name="query">Only diagnose these query ids (repeatable).</param>
		/// <param name="maxQueries">How many of the worst queries to send.</param>
		/// <param name="metric">The metric that ranks the queries. Defaults to nDCG.</param>
		/// <param name="provider">anthropic, openai or eis, overriding the configuration.</param>
		/// <param name="model">The model, overriding the configuration.</param>
		/// <param name="output">The folder for the diagnosis. Defaults to the set's folder.</param>
		/// <param name="dryRun">Say what would be sent, and send nothing.</param>
		/// <param name="concurrency">How many queries run at once.</param>
		/// <param name="noIndexInfo">Do not send the index mapping and settings to the model.</param>
		public static async Task<int> Diagnose(
			[Argument] string set,
			string target,
			string? config = null,
			string[]? query = null,
			int maxQueries = 5,
			string? metric = null,
			string? provider = null,
			string? model = null,
			string? output = null,
			bool dryRun = false,
			int concurrency = 4,
			bool noIndexInfo = false
		) =>
			await Cli()
				.DiagnoseAsync(
					set,
					target,
					config,
					query,
					maxQueries,
					metric,
					provider,
					model,
					output,
					dryRun,
					concurrency,
					CancellationToken.None,
					noIndexInfo
				)
				.ConfigureAwait(false);

		/// <summary>
		/// Say why a document is not the top result for a query, or does not appear at all. It runs the one query, takes the query of the request
		/// the target sent, and calls Elasticsearch _explain for the document and for the result above it. It prints both trees and the clauses
		/// that score them differently. A model reads them only with --llm. Works on dsl and builder targets.
		/// </summary>
		/// <param name="set">The judgement set.</param>
		/// <param name="target">The target to run: a dsl or builder target.</param>
		/// <param name="query">The id of the judged query to look at.</param>
		/// <param name="doc">The document that ranks too low or is missing. Defaults to the best-judged relevant document that is not the top result.</param>
		/// <param name="against">The document to compare it with. Defaults to the top result.</param>
		/// <param name="depth">Print each explanation only down to this level. The root is level 0. Without it, every level prints.</param>
		/// <param name="collapse">Show the boost, idf and tf of each BM25 term score on one line instead of as a subtree.</param>
		/// <param name="llm">Have a model read the explanations and propose a change. Sends the request, both explanations and the index summary to it. Writes {set}.{target}.why.md.</param>
		/// <param name="noIndexInfo">With --llm, do not send the index mapping and settings.</param>
		/// <param name="provider">anthropic, openai or eis, overriding the configuration.</param>
		/// <param name="model">The model, overriding the configuration.</param>
		/// <param name="config">The configuration file. Defaults to judy.yaml in the current folder.</param>
		/// <param name="output">The folder for the model's answer. Defaults to the set's folder.</param>
		/// <param name="dryRun">With --llm, say what would be sent, and send nothing.</param>
		/// <param name="noAnalyze">Skip the evidence calls _analyze, _termvectors and _validate/query. Query rules and synonym sets are still checked when the request or index names them.</param>
		/// <param name="maxFields">The most fields to run _analyze on.</param>
		public static async Task<int> Why(
			[Argument] string set,
			string target,
			string query,
			string? doc = null,
			string? against = null,
			int? depth = null,
			bool collapse = false,
			bool llm = false,
			bool noIndexInfo = false,
			string? provider = null,
			string? model = null,
			string? config = null,
			string? output = null,
			bool dryRun = false,
			bool noAnalyze = false,
			int maxFields = 4
		) =>
			await Cli()
				.WhyAsync(
					set,
					target,
					config,
					query,
					doc,
					against,
					depth,
					collapse,
					llm,
					noIndexInfo,
					provider,
					model,
					output,
					dryRun,
					CancellationToken.None,
					noAnalyze,
					maxFields
				)
				.ConfigureAwait(false);

		/// <summary>
		/// Have an LLM propose variants of a dsl, esql or tpuf target's template, or of the template derived from a builder's request, run each against the set and compare it with the
		/// current one. The model only sees queries outside the holdout, so the holdout shows whether a gain carries over.
		/// Variants are written next to the set; nothing in your configuration changes.
		/// </summary>
		/// <param name="set">The judgement set.</param>
		/// <param name="target">A dsl, esql, tpuf or builder target.</param>
		/// <param name="config">The configuration file. Defaults to judy.yaml in the current folder.</param>
		/// <param name="variants">How many variants to ask for.</param>
		/// <param name="maxQueries">How many of the worst training queries the model sees.</param>
		/// <param name="holdout">The share of queries kept from the model, chosen by a hash of the id.</param>
		/// <param name="metric">The metric to improve. Defaults to nDCG.</param>
		/// <param name="provider">anthropic, openai or eis, overriding the configuration.</param>
		/// <param name="model">The model, overriding the configuration.</param>
		/// <param name="output">The folder for the variants. Defaults to the set's folder.</param>
		/// <param name="dryRun">Say what would be sent, and send nothing.</param>
		/// <param name="concurrency">How many queries run at once.</param>
		/// <param name="noIndexInfo">Do not send the index mapping and settings to the model.</param>
		/// <param name="noJudge">Do not have the judge label the pages a variant returns that no one has judged. Without labels a variant is marked down for finding them.</param>
		/// <param name="maxCalls">With the judge on: the most model calls it may make to label those pages.</param>
		public static async Task<int> Suggest(
			[Argument] string set,
			string target,
			string? config = null,
			int variants = 3,
			int maxQueries = 8,
			double holdout = 0.3,
			string? metric = null,
			string? provider = null,
			string? model = null,
			string? output = null,
			bool dryRun = false,
			int concurrency = 4,
			bool noIndexInfo = false,
			bool noJudge = false,
			int maxCalls = 200
		) =>
			await Cli()
				.SuggestAsync(
					set,
					target,
					config,
					variants,
					maxQueries,
					holdout,
					metric,
					provider,
					model,
					output,
					dryRun,
					concurrency,
					CancellationToken.None,
					noIndexInfo,
					noJudge,
					maxCalls
				)
				.ConfigureAwait(false);

		/// <summary>
		/// Have an LLM write search queries for the documents in a corpus file (JSON lines, or an Elasticsearch bulk file), and
		/// build a judgement set in which each document is the perfect answer to its own queries. Good for a first look at a
		/// corpus; the other relevant documents stay unjudged until you run judge. With --index the documents come from the cluster, through
		/// the docs: mapping of judy.yaml, so no export is needed.
		/// </summary>
		/// <param name="corpus">A JSON-lines file of documents. Leave it out with --index.</param>
		/// <param name="index">Read a random sample of documents from this index instead of a file, with the id, title and text fields of the docs: mapping in judy.yaml.</param>
		/// <param name="cluster">With --index: the cluster of judy.yaml to read from. Defaults to the only one.</param>
		/// <param name="id">The field holding the document id.</param>
		/// <param name="title">The field holding the title.</param>
		/// <param name="text">The fields holding the text (repeatable).</param>
		/// <param name="perDoc">How many queries to ask for per document.</param>
		/// <param name="maxDocs">How many documents to use, sampled by a hash of the id.</param>
		/// <param name="name">The set's name. Defaults to the corpus file's name.</param>
		/// <param name="output">The file to write. Defaults to {name}.judgements.yaml.</param>
		/// <param name="provider">anthropic, openai or eis, overriding the configuration.</param>
		/// <param name="model">The model, overriding the configuration.</param>
		/// <param name="config">The configuration file with the judge section. Defaults to judy.yaml in the current folder.</param>
		/// <param name="k">The depth the set measures at.</param>
		/// <param name="dryRun">Say how many calls it would make, and send nothing.</param>
		/// <param name="concurrency">How many documents are asked about at once.</param>
		public static async Task<int> Synthesize(
			[Argument] string? corpus = null,
			string? index = null,
			string? cluster = null,
			string id = "id",
			string? title = null,
			string[]? text = null,
			int perDoc = 2,
			int maxDocs = 50,
			string? name = null,
			string? output = null,
			string? provider = null,
			string? model = null,
			string? config = null,
			int k = 10,
			bool dryRun = false,
			int concurrency = 4
		) =>
			await Cli()
				.SynthesizeAsync(
					corpus,
					id,
					title,
					text,
					perDoc,
					maxDocs,
					name,
					output,
					provider,
					model,
					config,
					k,
					dryRun,
					concurrency,
					CancellationToken.None,
					index,
					cluster
				)
				.ConfigureAwait(false);

		/// <summary>Review LLM labels and grades one by one. Approve a label (it then counts as a human rating), reject it (it is ignored and not asked again) or skip it. Approve a grade, or override it with the other verdict; neither is graded again.</summary>
		/// <param name="set">The judgement set.</param>
		/// <param name="calibrate">Review a stratified sample of the labels nobody has looked at, then report how often you agreed with the model per grade. Says which grades are safe to approve in bulk.</param>
		/// <param name="sample">With --calibrate: how many labels to review.</param>
		/// <param name="approveGrade">Approve every unreviewed label of this grade. Needs enough reviewed labels with 95% agreement, unless --force.</param>
		/// <param name="force">With --approve-grade: approve without the agreement.</param>
		public static int Review([Argument] string set, bool calibrate = false, int sample = 30, int? approveGrade = null, bool force = false) =>
			approveGrade is { } grade
				? Cli().ApproveGrade(set, grade, force)
				: calibrate ? Cli().Calibrate(set, sample, Console.In) : Cli().Review(set, null, Console.In);

		private static JudyCli Cli() => new(Console.Out, Console.Error, Directory.GetCurrentDirectory(), Environment.GetEnvironmentVariable);
	}

	/// <summary>Convert judgement lists from other tools.</summary>
	internal sealed class ImportCommands
	{
		/// <summary>
		/// Turn a query log into a judgement set: the queries (merged by case and spacing, most searched first) with no judgements yet. Judge
		/// it against each target with `judy judge`, then `judy review`. Lines are `query`, `query TAB count` or `query,count`. No model call.
		/// </summary>
		/// <param name="log">The query log.</param>
		/// <param name="name">The set's name.</param>
		/// <param name="output">Where to write the set. Defaults to NAME.judgements.yaml.</param>
		/// <param name="max">The most queries to keep (0 for all). The most searched are kept.</param>
		/// <param name="minCount">The fewest searches a query needs.</param>
		/// <param name="k">The depth of the set.</param>
		/// <param name="force">Replace an existing set.</param>
		public static int Queries(
			[Argument] string log,
			string name,
			string? output = null,
			int max = 200,
			long minCount = 1,
			int k = 10,
			bool force = false
		) => Cli().ImportQueries(log, name, output, max, minCount, k, force);

		/// <summary>Convert a folder of docs-builder relevance sets (*.json) into judgement sets. A floor becomes gates.</summary>
		/// <param name="directory">The folder holding the .json sets.</param>
		/// <param name="output">The folder to write the .judgements.yaml files to. Defaults to the current folder.</param>
		public static int DocsBuilder([Argument] string directory, string? output = null) => Cli().ImportDocsBuilder(directory, output);

		/// <summary>Convert website-search's judgements.csv into a judgement set.</summary>
		/// <param name="csv">The judgements.csv file.</param>
		/// <param name="output">The file to write. Defaults to {name}.judgements.yaml.</param>
		/// <param name="name">The set's name. Defaults to website-search.</param>
		public static int WebsiteSearch([Argument] string csv, string? output = null, string? name = null) => Cli().ImportWebsiteSearch(csv, output, name);

		/// <summary>
		/// Import WANDS, Wayfair's product search dataset (MIT, github.com/wayfair/WANDS), as an example: its 480 judged queries become
		/// a judgement set (Exact 3, Partial 1, Irrelevant 0). With no folder it downloads the dataset at a pinned commit. With --cluster
		/// or --url it also creates an index and loads the 42,994 products into it.
		/// </summary>
		/// <param name="directory">A folder already holding query.csv, label.csv and product.csv. Leave it out to download them.</param>
		/// <param name="output">The folder to write wands.judgements.yaml, judy.yaml and queries/ to. Defaults to the current folder. A judy.yaml already there is left as it is.</param>
		/// <param name="commit">The commit, tag or branch of wayfair/WANDS to download. Defaults to the one judy was built against.</param>
		/// <param name="cluster">A cluster in judy.yaml to load the products into.</param>
		/// <param name="url">An Elasticsearch URL to load the products into, instead of --cluster. Accepts env:NAME.</param>
		/// <param name="apiKey">The API key for --url. Accepts env:NAME.</param>
		/// <param name="config">The configuration file for --cluster. Defaults to judy.yaml.</param>
		/// <param name="index">The index to create. Defaults to judy-wands.</param>
		/// <param name="noSemantic">Leave out the semantic_text field, so loading runs no inference.</param>
		/// <param name="inferenceId">The inference endpoint for the semantic_text field. Defaults to the cluster's default.</param>
		/// <param name="recreate">Delete the index first when it already exists.</param>
		/// <param name="backend">The search engine to load the products into: elasticsearch (the default) or turbopuffer. For turbopuffer, --index is the namespace, only the lexical target is written, and the load writes to a real namespace: pass --region (such as env:TURBOPUFFER_REGION), --url or --cluster to load; --api-key defaults to env:TURBOPUFFER_API_KEY; --recreate deletes the namespace first.</param>
		/// <param name="region">For turbopuffer: the region to load into, as env:NAME or a literal such as gcp-us-central1.</param>
		/// <param name="embedModel">For turbopuffer: an embedding model, such as nvidia/nemotron-3-embed-8b. Turbopuffer embeds every product at write time and bills it per token; judy then also writes a semantic and a hybrid target. Which models a region offers is in Turbopuffer's embedding docs.</param>
		public static async Task<int> Wands(
			[Argument] string? directory = null,
			string? output = null,
			string? commit = null,
			string? cluster = null,
			string? url = null,
			string? apiKey = null,
			string? config = null,
			string index = "judy-wands",
			bool noSemantic = false,
			string? inferenceId = null,
			bool recreate = false,
			string backend = "elasticsearch",
			string? region = null,
			string? embedModel = null
		) =>
			await Cli()
				.ImportWandsAsync(
					directory,
					output,
					commit,
					cluster,
					url,
					apiKey,
					config,
					index,
					noSemantic,
					inferenceId,
					recreate,
					CancellationToken.None,
					backend,
					region,
					embedModel
				)
				.ConfigureAwait(false);

		/// <summary>Convert TREC topics and qrels into a judgement set.</summary>
		/// <param name="topics">Topics: one line per query, the id then the text.</param>
		/// <param name="qrels">Qrels: query id, iteration, document id, grade.</param>
		/// <param name="output">The file to write. Defaults to {name}.judgements.yaml.</param>
		/// <param name="name">The set's name. Defaults to the qrels file's name.</param>
		/// <param name="k">The depth to measure at.</param>
		public static int Trec([Argument] string topics, [Argument] string qrels, string? output = null, string? name = null, int k = 10) =>
			Cli().ImportTrec(topics, qrels, output, name, k);

		private static JudyCli Cli() => new(Console.Out, Console.Error, Directory.GetCurrentDirectory(), Environment.GetEnvironmentVariable);
	}

	/// <summary>Write judy's data in other tools' formats.</summary>
	internal sealed class ExportCommands
	{
		/// <summary>Write a judgement set's topics and qrels in TREC format.</summary>
		/// <param name="set">The judgement set.</param>
		/// <param name="output">The folder to write to. Defaults to the current folder.</param>
		public static int Trec([Argument] string set, string? output = null) => Cli().ExportTrec(set, output);

		/// <summary>Write the run behind a results file in trec_eval's format, to check judy's numbers with trec_eval or ranx.</summary>
		/// <param name="results">A results file.</param>
		/// <param name="output">The file to write. Defaults to {name}.run.</param>
		public static int Run([Argument] string results, string? output = null) => Cli().ExportRun(results, output);

		private static JudyCli Cli() => new(Console.Out, Console.Error, Directory.GetCurrentDirectory(), Environment.GetEnvironmentVariable);
	}
}
