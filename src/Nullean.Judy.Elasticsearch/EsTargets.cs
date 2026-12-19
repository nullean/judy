using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Nullean.Judy.Running;
using Nullean.Judy.Targets;

namespace Nullean.Judy.Elasticsearch;

/// <summary>A Query DSL template run against an index. judy renders and sends the request, so it always knows what was sent.</summary>
public sealed class DslTarget(
	string name,
	EsClient client,
	string index,
	JsonNode template,
	DocFields fields
) : ISearchTarget, IDocLookup, IIndexInfo, IDocExplain, IDocEvidence, IPrefixSearch
{
	/// <inheritdoc />
	public Task<string> GatherAsync(JsonNode query, DocExplanation? doc, EvidenceOptions options, CancellationToken cancellationToken) =>
		EsEvidence.GatherAsync(client, index, query, doc, options, cancellationToken);

	/// <inheritdoc />
	public Task<DocExplanation> ExplainAsync(JsonNode query, string docId, CancellationToken cancellationToken) =>
		EsExplain.ExplainAsync(client, index, fields, query, docId, cancellationToken);

	/// <inheritdoc />
	public string Name { get; } = name;

	/// <inheritdoc />
	public Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken) => SearchWithAsync(template, request, cancellationToken);

	/// <inheritdoc />
	public Func<SearchRequest, CancellationToken, Task<SearchOutcome>>? PrefixSearch =>
		WithPrefix(template) is { } prefixed ? (request, cancellationToken) => SearchWithAsync(prefixed, request, cancellationToken) : null;

	/// <summary>
	/// A copy of the template in which <c>multi_match</c> has type <c>bool_prefix</c> and <c>match</c> is <c>match_bool_prefix</c>, so the last term
	/// matches by its start. Null when the template has neither.
	/// </summary>
	internal static JsonNode? WithPrefix(JsonNode template)
	{
		var copy = template.DeepClone();
		return Prefix(copy) ? copy : null;
	}

	private static bool Prefix(JsonNode? node)
	{
		var changed = false;
		switch (node)
		{
			case JsonObject obj:
				foreach (var (key, value) in obj.ToList())
				{
					if (key == "multi_match" && value is JsonObject multi)
					{
						multi.Remove("type");
						multi["type"] = "bool_prefix";
						changed = true;
					}
					else if (key == "match" && value is JsonObject { Count: 1 } match && match.First().Value is JsonObject or JsonValue)
					{
						var (field, spec) = match.First();
						obj.Remove("match");
						obj["match_bool_prefix"] = new JsonObject { [field] = spec?.DeepClone() };
						changed = true;
					}
					else
						changed |= Prefix(value);
				}

				break;
			case JsonArray array:
				foreach (var item in array.ToList())
					changed |= Prefix(item);
				break;
		}

		return changed;
	}

	private async Task<SearchOutcome> SearchWithAsync(JsonNode template, SearchRequest request, CancellationToken cancellationToken)
	{
		var body = JsonTemplate.Render(template, request) as JsonObject ?? throw new FormatException("A Query DSL template must be a JSON object.");
		// A template may list the requests its search sends after the first when a page comes back empty, under a key judy removes before sending.
		body.Remove(RetriesKey, out var retries);
		var outcome = await EsExecutor.RunDslAsync(client, index, body, request.Size, fields, cancellationToken).ConfigureAwait(false);
		foreach (var retry in retries as JsonArray ?? [])
		{
			if (outcome.Hits.Count > 0)
				break;
			if (retry is JsonObject retryBody)
				outcome = await EsExecutor.RunDslAsync(client, index, retryBody, request.Size, fields, cancellationToken).ConfigureAwait(false);
		}

		return outcome;
	}

	/// <summary>
	/// The key of a template that lists retries: an array of requests judy sends in order while the page is empty, the same rule it follows for a
	/// builder's <c>retries</c>. judy removes the key before sending, and scores the last request it ran.
	/// </summary>
	public const string RetriesKey = "_judy_retries";

	/// <inheritdoc />
	public async Task<string?> DescribeIndexAsync(CancellationToken cancellationToken) =>
		await IndexSummary.FetchAsync(client, index, cancellationToken).ConfigureAwait(false);

	/// <inheritdoc />
	public async Task<IReadOnlyList<Hit>> LookupAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
	{
		if (ids.Count == 0)
			return [];
		var body = new JsonObject
		{
			["size"] = ids.Count,
			["query"] = new JsonObject { ["terms"] = new JsonObject { [fields.Id] = new JsonArray([.. ids.Select(i => (JsonNode?)JsonValue.Create(i))]) } },
		};
		return (await EsExecutor.RunDslAsync(client, index, body, ids.Count, fields, cancellationToken).ConfigureAwait(false)).Hits;
	}

	/// <inheritdoc />
	public ValueTask DisposeAsync()
	{
		client.Dispose();
		return ValueTask.CompletedTask;
	}
}

/// <summary>An ES|QL query with named parameters (<c>?query</c>, <c>?size</c>, <c>?your_param</c>).</summary>
public sealed partial class EsqlTarget(string name, EsClient client, string queryTemplate, DocFields fields) : ISearchTarget, IIndexInfo
{
	/// <inheritdoc />
	public string Name { get; } = name;

	/// <inheritdoc />
	public Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken) =>
		EsExecutor.RunEsqlAsync(client, queryTemplate, EsExecutor.Parameters(request), fields, cancellationToken);

	/// <inheritdoc />
	public async Task<string?> DescribeIndexAsync(CancellationToken cancellationToken)
	{
		var index = FromIndex(queryTemplate);
		return index is null ? null : await IndexSummary.FetchAsync(client, index, cancellationToken).ConfigureAwait(false);
	}

	/// <summary>The index in the first <c>FROM</c> command, or null when it is a parameter (<c>??idx</c>) or cannot be read.</summary>
	internal static string? FromIndex(string query)
	{
		var match = FromPattern().Match(query);
		return match.Success && !match.Groups[1].Value.Contains('?', StringComparison.Ordinal) ? match.Groups[1].Value : null;
	}

	[System.Text.RegularExpressions.GeneratedRegex(@"^\s*(?:FROM|from)\s+([^\s|]+)", System.Text.RegularExpressions.RegexOptions.Multiline | System
		.Text
		.RegularExpressions
		.RegexOptions
		.CultureInvariant)]
	private static partial System.Text.RegularExpressions.Regex FromPattern();

	/// <inheritdoc />
	public ValueTask DisposeAsync()
	{
		client.Dispose();
		return ValueTask.CompletedTask;
	}
}

/// <summary>A builder's request as a template and the index it goes to.</summary>
public sealed record DerivedTemplate(string Index, string Template);

/// <summary>
/// A query builder that is your own code. By default judy starts the command once for each query, gives it the request on
/// standard input (closed after the line) and as environment variables, and stops it after its first line of output; the answer's
/// <c>id</c> is optional then. That is slower, but a shell script can be a builder. With <c>longLived</c> judy instead starts the
/// command once and talks to it in JSON lines: for each query it writes
/// <c>{"v":1,"id":n,"query":"...","size":10,"queryId":"...","params":{...}}</c> and reads one line back, either
/// <c>{"id":n,"dsl":{...},"index":"optional"}</c> or <c>{"id":n,"esql":"...","params":[{"name":value}]}</c> or
/// <c>{"id":n,"error":"why"}</c>. judy then runs the request itself, so it records exactly what was sent. A <c>dsl</c> answer may add
/// <c>"retries":[{...}]</c>: the requests the search sends after the first when a page comes back empty. judy runs them in order
/// until one returns hits, and scores and records the last one it ran.
/// </summary>
public sealed class BuilderTarget : ISearchTarget, IIndexInfo, IDocLookup, IDocExplain, IDocEvidence
{
	private readonly string _name;
	private readonly EsClient _client;
	private readonly string? _defaultIndex;
	private readonly DocFields _fields;
	private readonly IReadOnlyList<string> _command;
	private readonly string? _workingDirectory;
	private readonly TimeSpan _timeout;
	private readonly bool _perQuery;
	private readonly SemaphoreSlim _turn = new(1, 1);
	private Process? _process;
	private readonly StringBuilder _stderr = new();
	private long _next;

	/// <inheritdoc />
	public async Task<string?> DescribeIndexAsync(CancellationToken cancellationToken) =>
		_defaultIndex is null ? null : await IndexSummary.FetchAsync(_client, _defaultIndex, cancellationToken).ConfigureAwait(false);

	/// <summary>Creates the target; the process starts on the first search.</summary>
	public BuilderTarget(
		string name,
		EsClient client,
		string? defaultIndex,
		DocFields fields,
		IReadOnlyList<string> command,
		string? workingDirectory,
		TimeSpan? timeout = null,
		bool longLived = false
	)
	{
		_perQuery = !longLived;
		_name = name;
		_client = client;
		_defaultIndex = defaultIndex;
		_fields = fields;
		_command = command;
		_workingDirectory = workingDirectory;
		_timeout = timeout ?? TimeSpan.FromSeconds(60);
	}

	/// <inheritdoc />
	public string Name => _name;

	/// <inheritdoc />
	public async Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
	{
		var answer = await AnswerAsync(request, cancellationToken).ConfigureAwait(false);
		if (answer["error"] is { } error)
			throw new InvalidOperationException($"The query builder reported an error: {error.GetValue<string>()}");
		if (answer["dsl"] is JsonObject dsl)
		{
			var index = answer["index"]?.GetValue<string>() ?? _defaultIndex ??
				throw new InvalidOperationException("The query builder returned a Query DSL request without an index, and the target sets no index.");
			var outcome = await EsExecutor.RunDslAsync(_client, index, dsl, request.Size, _fields, cancellationToken).ConfigureAwait(false);
			// A search that retries on an empty page (a fallback, a typo retry) lists the later requests; judy follows them as it would.
			foreach (var retry in answer["retries"] as JsonArray ?? [])
			{
				if (outcome.Hits.Count > 0)
					break;
				if (retry is JsonObject retryDsl)
					outcome = await EsExecutor.RunDslAsync(_client, index, retryDsl, request.Size, _fields, cancellationToken).ConfigureAwait(false);
			}

			return outcome with { Mode = DeclaredMode(answer) };
		}

		if (answer["esql"] is { } esql)
		{
			List<KeyValuePair<string, JsonNode?>> parameters = [];
			foreach (var item in answer["params"]?.AsArray() ?? [])
			{
				if (item is JsonObject o)
				{
					foreach (var (key, value) in o)
						parameters.Add(new(key, value));
				}
			}

			return await EsExecutor.RunEsqlAsync(_client, esql.GetValue<string>(), parameters, _fields, cancellationToken).ConfigureAwait(false) with
			{
				Mode = DeclaredMode(answer)
			};
		}

		throw new InvalidOperationException("The query builder's answer has none of dsl, esql or error.");
	}

	/// <inheritdoc />
	/// <remarks>The index is the one the builder names for a stand-in query, else the target's default. An ES|QL builder names none, so it has no lookup.</remarks>
	public async Task<IReadOnlyList<Hit>> LookupAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
	{
		if (ids.Count == 0)
			return [];
		var answer = await AnswerAsync(new SearchRequest(StandInQuery, 1, new Dictionary<string, string>()), cancellationToken).ConfigureAwait(false);
		var index = answer["index"]?.GetValue<string>() ?? _defaultIndex ??
			throw new InvalidOperationException($"{_name} names no index, so a page cannot be looked up by id.");
		var body = new JsonObject
		{
			["size"] = ids.Count,
			["query"] = new JsonObject { ["terms"] = new JsonObject { [_fields.Id] = new JsonArray([.. ids.Select(i => (JsonNode?)JsonValue.Create(i))]) } },
		};
		return (await EsExecutor.RunDslAsync(_client, index, body, ids.Count, _fields, cancellationToken).ConfigureAwait(false)).Hits;
	}

	/// <inheritdoc />
	public async Task<string> GatherAsync(JsonNode query, DocExplanation? doc, EvidenceOptions options, CancellationToken cancellationToken)
	{
		var answer = await AnswerAsync(new SearchRequest(StandInQuery, 1, new Dictionary<string, string>()), cancellationToken).ConfigureAwait(false);
		var index = answer["index"]?.GetValue<string>() ?? _defaultIndex ??
			throw new InvalidOperationException($"{_name} names no index, so evidence cannot be gathered.");
		return await EsEvidence.GatherAsync(_client, index, query, doc, options, cancellationToken).ConfigureAwait(false);
	}

	/// <inheritdoc />
	/// <remarks>The index is the one the builder names for a stand-in query, else the target's default, as for <see cref="LookupAsync"/>.</remarks>
	public async Task<DocExplanation> ExplainAsync(JsonNode query, string docId, CancellationToken cancellationToken)
	{
		var answer = await AnswerAsync(new SearchRequest(StandInQuery, 1, new Dictionary<string, string>()), cancellationToken).ConfigureAwait(false);
		var index = answer["index"]?.GetValue<string>() ?? _defaultIndex ??
			throw new InvalidOperationException($"{_name} names no index, so a document cannot be explained.");
		return await EsExplain.ExplainAsync(_client, index, _fields, query, docId, cancellationToken).ConfigureAwait(false);
	}

	private async Task<JsonObject> AnswerAsync(SearchRequest request, CancellationToken cancellationToken)
	{
		JsonObject answer;
		await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			answer = await AskAsync(request, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_turn.Release();
		}

		if (answer["error"] is { } error)
			throw new InvalidOperationException($"The query builder reported an error: {error.GetValue<string>()}");
		return answer;
	}

	private const string StandInQuery = "judyquerysentinel secondsentinelword thirdsentinelword";

	/// <summary>Queries of one, three and eight words. A builder that shapes its request by the length of the query shows it on one of them.</summary>
	private static readonly string[] ProbeQueries =
	[
		"judyprobeone",
		"judyprobetwo plainwordtwo lastwordtwo",
		"judyprobethree alpha beta gamma delta epsilon zeta eta",
	];

	/// <summary>
	/// Turns the builder's request into a Query DSL template, for <c>judy suggest</c>, which rewrites templates. The builder is asked for the
	/// request of a stand-in query, whose text becomes <c>{{query}}</c>. Then it is asked for three probe queries of one, three and eight words:
	/// the template filled with each must equal what the builder builds for it. A builder that retries on an empty page gets its retries in the
	/// template, under <see cref="DslTarget.RetriesKey"/>, and they must round-trip the same way. A builder that shapes its request by the
	/// query, rewrites the query text, or answers ES|QL cannot be a template and is refused with the reason.
	/// </summary>
	/// <param name="size">The depth the request is built for; the template keeps it.</param>
	/// <param name="parameters">The target's tuning parameters, as a run passes them.</param>
	/// <param name="cancellationToken">Cancels the builder calls.</param>
	/// <exception cref="InvalidOperationException">The builder's request cannot be made a template; the message says why.</exception>
	public async Task<DerivedTemplate> DeriveTemplateAsync(int size, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken)
	{
		var first = await AnswerAsync(new SearchRequest(StandInQuery, size, parameters), cancellationToken).ConfigureAwait(false);
		if (first["esql"] is not null)
			throw new InvalidOperationException(
				$"suggest cannot derive a template from {_name}: its builder answers ES|QL, and only Query DSL builders can be templates."
			);
		if (first["dsl"] is not JsonObject dsl)
			throw new InvalidOperationException($"suggest cannot derive a template from {_name}: its builder's answer has no dsl.");
		var index = first["index"]?.GetValue<string>() ?? _defaultIndex ??
			throw new InvalidOperationException($"suggest cannot derive a template from {_name}: its builder names no index and the target sets none.");

		var template = (JsonObject)TemplateOf(dsl, "request");
		var retries = new JsonArray();
		var number = 0;
		foreach (var retry in first["retries"] as JsonArray ?? [])
		{
			number++;
			if (retry is not JsonObject retryDsl)
				throw new InvalidOperationException($"suggest cannot derive a template from {_name}: retry {number} is not a Query DSL request.");
			retries.Add(TemplateOf(retryDsl, $"retry {number}"));
		}

		if (retries.Count > 0)
			template[DslTarget.RetriesKey] = retries;

		foreach (var probe in ProbeQueries)
		{
			var answer = await AnswerAsync(new SearchRequest(probe, size, parameters), cancellationToken).ConfigureAwait(false);
			var rendered = JsonTemplate.Render(template, new SearchRequest(probe, size, parameters)).ToJsonString();
			var answerIndex = answer["index"]?.GetValue<string>() ?? _defaultIndex;
			if (answer["dsl"] is not JsonObject expected || Expected(expected, answer["retries"]) != rendered || answerIndex != index)
				throw new InvalidOperationException(
					$"suggest cannot derive a template from {_name}: its builder builds a different request shape for another query ('{probe}'), so a template would not score what the builder scores."
				);
		}

		return new DerivedTemplate(index, template.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
	}

	/// <summary>A request with the stand-in query text replaced by <c>{{query}}</c>.</summary>
	private JsonNode TemplateOf(JsonObject request, string what)
	{
		var text = request.ToJsonString();
		if (!text.Contains(StandInQuery, StringComparison.Ordinal))
			throw new InvalidOperationException($"suggest cannot derive a template from {_name}: its {what} does not carry the query text unchanged.");
		var filled = text.Replace(StandInQuery, "{{query}}", StringComparison.Ordinal);
		if (filled.Contains("sentinel", StringComparison.Ordinal))
			throw new InvalidOperationException($"suggest cannot derive a template from {_name}: its {what} rewrites or splits the query text.");
		return JsonNode.Parse(filled)!;
	}

	/// <summary>What a template should render to: the builder's request, with its retries under the retries key.</summary>
	private static string Expected(JsonObject dsl, JsonNode? retries)
	{
		var copy = (JsonObject)dsl.DeepClone();
		if (retries is JsonArray { Count: > 0 } list)
			copy[DslTarget.RetriesKey] = list.DeepClone();
		return copy.ToJsonString();
	}

	private async Task<JsonObject> AskAsync(SearchRequest request, CancellationToken cancellationToken)
	{
		var id = ++_next;
		var process = _perQuery ? Start(request) : EnsureStarted();
		var message = new JsonObject
		{
			["v"] = 1,
			["id"] = id,
			["query"] = request.Query,
			["size"] = request.Size,
			["queryId"] = request.QueryId,
			["params"] = new JsonObject(request.Params.Select(p => new KeyValuePair<string, JsonNode?>(p.Key, JsonTemplate.Typed(p.Value)))),
		};

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(_timeout);
		try
		{
			try
			{
				await process.StandardInput.WriteLineAsync(message.ToJsonString().AsMemory(), timeout.Token).ConfigureAwait(false);
				await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);
				if (_perQuery)
					process.StandardInput.Close();
			}
			catch (IOException) when (_perQuery)
			{
				// a script that answered from the environment without reading standard input has already exited
			}

			while (true)
			{
				var line = await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false) ??
					throw new InvalidOperationException($"The query builder exited ({Describe(process)}) before answering.{StderrTail()}");
				if (line.Length == 0)
					continue;
				JsonObject? answer;
				try
				{
					answer = JsonNode.Parse(line) as JsonObject;
				}
				catch (System.Text.Json.JsonException)
				{
					throw new InvalidOperationException(
						$"The query builder wrote a line that is not JSON: {(line.Length <= 120 ? line : line[..120] + "...")}"
					);
				}

				if (answer is null)
					throw new InvalidOperationException("The query builder wrote a line that is not a JSON object.");
				if (!_perQuery && answer["id"]?.GetValue<long>() != id)
					continue; // an answer to an earlier request that timed out
				return answer;
			}
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			Kill(process);
			throw new TimeoutException($"The query builder did not answer within {_timeout.TotalSeconds:0} seconds; it was stopped.{StderrTail()}");
		}
		finally
		{
			if (_perQuery)
				Stop(process);
		}
	}

	/// <summary>The mode a builder states for its request (<c>"mode": "semantic"</c>), which wins over what judy infers.</summary>
	private static string? DeclaredMode(JsonObject answer) =>
		answer["mode"] is JsonValue v && v.TryGetValue<string>(out var mode) && mode is "lexical" or "semantic" or "hybrid" ? mode : null;

	private Process EnsureStarted()
	{
		if (_process is { HasExited: false })
			return _process;
		return _process = Start(null);
	}

	/// <summary>Starts the command. For a per-query builder the request also goes into the environment, so a script need not parse JSON.</summary>
	private Process Start(SearchRequest? request)
	{
		lock (_stderr)
			_stderr.Clear();
		// a relative path to the program ("./router.sh") is relative to the target's folder, not to wherever judy was started
		var program = _command[0];
		if (_workingDirectory is not null && !Path.IsPathRooted(program) && program.AsSpan().IndexOfAny('/', '\\') >= 0)
			program = Path.GetFullPath(Path.Combine(_workingDirectory, program));
		var info = new ProcessStartInfo(program)
		{
			RedirectStandardInput = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
			StandardInputEncoding = new UTF8Encoding(false),
			StandardOutputEncoding = Encoding.UTF8,
		};
		foreach (var arg in _command.Skip(1))
			info.ArgumentList.Add(arg);
		if (_perQuery && request is not null)
		{
			info.Environment["JUDY_QUERY"] = request.Query;
			info.Environment["JUDY_SIZE"] = request.Size.ToString(System.Globalization.CultureInfo.InvariantCulture);
			info.Environment["JUDY_QUERY_ID"] = request.QueryId ?? "";
			foreach (var (key, value) in request.Params)
				info.Environment["JUDY_PARAM_" + EnvName(key)] = value;
		}

		if (_workingDirectory is not null)
			info.WorkingDirectory = _workingDirectory;
		Process process;
		try
		{
			process = Process.Start(info) ?? throw new InvalidOperationException("The query builder did not start.");
		}
		catch (System.ComponentModel.Win32Exception e)
		{
			throw new InvalidOperationException($"The query builder command '{_command[0]}' could not be started: {e.Message}", e);
		}

		process.ErrorDataReceived += (_, e) =>
		{
			if (e.Data is null)
				return;
			lock (_stderr)
			{
				_stderr.AppendLine(e.Data);
				if (_stderr.Length > 4000)
					_stderr.Remove(0, _stderr.Length - 2000);
			}
		};
		process.BeginErrorReadLine();
		return process;
	}

	/// <summary>A parameter name as an environment variable name: upper case, anything else an underscore.</summary>
	private static string EnvName(string name) => new([.. name.Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToUpperInvariant(c) : '_')]);

	/// <summary>Ends a per-query process: it has answered, so it gets a moment to exit and is killed if it does not.</summary>
	private static void Stop(Process process)
	{
		try
		{
			if (!process.HasExited && !process.WaitForExit(2000))
				Kill(process);
		}
		catch (InvalidOperationException)
		{
			// already gone
		}

		process.Dispose();
	}

	private string StderrTail()
	{
		lock (_stderr)
			return _stderr.Length == 0 ? "" : $" Its error output ended with: {_stderr.ToString().Trim()}";
	}

	private static string Describe(Process process)
	{
		try
		{
			return process.HasExited ? $"exit code {process.ExitCode}" : "still running";
		}
		catch (InvalidOperationException)
		{
			return "unknown status";
		}
	}

	private static void Kill(Process? process)
	{
		try
		{
			process?.Kill(entireProcessTree: true);
		}
		catch (InvalidOperationException)
		{
			// already gone
		}
	}

	/// <inheritdoc />
	public ValueTask DisposeAsync()
	{
		try
		{
			_process?.StandardInput.Close();
			if (_process is { HasExited: false } && !_process.WaitForExit(2000))
				Kill(_process);
		}
		catch (InvalidOperationException)
		{
			// already gone
		}

		_process?.Dispose();
		_turn.Dispose();
		_client.Dispose();
		return ValueTask.CompletedTask;
	}
}
