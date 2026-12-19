using System.Text.Json.Nodes;
using Nullean.Judy.Running;
using Nullean.Judy.Targets;

namespace Nullean.Judy.Turbopuffer;

/// <summary>
/// A Turbopuffer namespace searched with a <c>rank_by</c> request template. The template is rendered like any judy template, so a query cannot change the shape
/// of the request. It covers BM25, vector search (with <c>Embed</c> so Turbopuffer makes the vector) and hybrid requests.
/// </summary>
public sealed class TpufTarget(
	string name,
	TpufClient client,
	string ns,
	JsonNode template,
	DocFields fields
) : ISearchTarget, IDocLookup, IIndexInfo, IDocScoreBreakdown, IAnnRecall, ISchemaTunable, IPrefixSearch, IDocSample
{
	private const int RrfK = 60;
	private Task<JsonNode>? _metadata;

	/// <inheritdoc />
	public string Name { get; } = name;

	/// <inheritdoc />
	public Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken) => SearchWithAsync(template, request, cancellationToken);

	/// <inheritdoc />
	public Func<SearchRequest, CancellationToken, Task<SearchOutcome>>? PrefixSearch =>
		WithPrefix(template) is { } prefixed ? (request, cancellationToken) => SearchWithAsync(prefixed, request, cancellationToken) : null;

	/// <summary>A copy of the template whose BM25 clauses match the last query token as a prefix (<c>last_as_prefix</c>), or null when it has none.</summary>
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
			case JsonArray { Count: >= 3 } clause when clause[1] is JsonValue v && v.TryGetValue<string>(out var op) && op == "BM25":
				if (clause.Count == 3)
				{
					clause.Add((JsonNode)new JsonObject { ["last_as_prefix"] = true });
					changed = true;
				}
				else if (clause[3] is JsonObject options)
				{
					options["last_as_prefix"] = true;
					changed = true;
				}

				break;
			case JsonArray array:
				foreach (var item in array.ToList())
					changed |= Prefix(item);
				break;
			case JsonObject obj:
				foreach (var item in obj.Select(p => p.Value).ToList())
					changed |= Prefix(item);
				break;
		}

		return changed;
	}

	private async Task<SearchOutcome> SearchWithAsync(JsonNode template, SearchRequest request, CancellationToken cancellationToken)
	{
		var body = JsonTemplate.Render(template, request) as JsonObject ?? throw new FormatException("A tpuf template must be a JSON object.");
		if (body["queries"] is null && body["limit"] is null && body["top_k"] is null)
			body["limit"] = request.Size;
		if (body["include_attributes"] is null && body["exclude_attributes"] is null && Attributes() is { Count: > 0 } wanted)
			body["include_attributes"] = new JsonArray([.. wanted.Select(a => (JsonNode)JsonValue.Create(a))]);

		var response = await client.QueryAsync(ns, body, cancellationToken).ConfigureAwait(false);
		var hits = ToHits(Rows(response), request.Size);
		return new SearchOutcome(hits, body.ToJsonString(), RankBy.Mode(body));
	}

	/// <summary>Whether disposing the target also disposes the client. A branch shares the client of the target it was made from, so it does not.</summary>
	internal bool OwnsClient { get; init; } = true;

	/// <summary>How often a branch is polled for the change to take effect. Tests shorten it.</summary>
	internal TimeSpan SettlePoll { get; init; } = TimeSpan.FromSeconds(5);

	/// <summary>Waits between polls. Tests replace it.</summary>
	internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

	/// <inheritdoc />
	public string BranchNote =>
		"A branch is an instant copy-on-write clone that Turbopuffer bills at a flat $0.032 plus its storage while it exists. judy deletes each branch when it has scored it.";

	/// <inheritdoc />
	public async Task<IReadOnlyDictionary<string, string>> CurrentSettingsAsync(IReadOnlyList<string> settings, CancellationToken cancellationToken)
	{
		var metadata = await MetadataAsync(cancellationToken).ConfigureAwait(false);
		return settings.ToDictionary(k => k, k => TpufSchemaSettings.Current(metadata, k), StringComparer.Ordinal);
	}

	/// <inheritdoc />
	public async Task<SchemaBranch> BranchWithAsync(
		IReadOnlyDictionary<string, string> settings,
		IReadOnlyList<SearchRequest> probes,
		TimeSpan timeout,
		CancellationToken cancellationToken
	)
	{
		var branchNs = $"judy-tune-{Guid.NewGuid():N}"[..20];
		await client.BranchAsync(ns, branchNs, cancellationToken).ConfigureAwait(false);
		var branch = new TpufTarget(Name, client, branchNs, template, fields) { OwnsClient = false };

		async ValueTask Delete()
		{
			// the branch is billed for its storage, so a failed cleanup is not swallowed: the message names the namespace to delete
			try
			{
				await client.DeleteNamespaceAsync(branchNs, CancellationToken.None).ConfigureAwait(false);
			}
			catch (HttpRequestException e)
			{
				throw new HttpRequestException($"The branch '{branchNs}' was not deleted and is billed until you delete it: {e.Message}", e);
			}
		}

		try
		{
			var metadata = await client.MetadataAsync(branchNs, cancellationToken).ConfigureAwait(false);
			var before = await FingerprintAsync(branch, probes, cancellationToken).ConfigureAwait(false);
			await client.SchemaAsync(branchNs, TpufSchemaSettings.Patch(metadata, settings), cancellationToken).ConfigureAwait(false);
			var note = await TpufSchemaSettings.SettleAsync(
				() => FingerprintAsync(branch, probes, cancellationToken),
				before,
				SettlePoll,
				timeout,
				stablePolls: 3,
				Delay,
				cancellationToken
			).ConfigureAwait(false);
			return new SchemaBranch(branch, note, Delete);
		}
		catch
		{
			await Delete().ConfigureAwait(false);
			throw;
		}
	}

	/// <inheritdoc />
	public async Task ApplyAsync(IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
	{
		var metadata = await MetadataAsync(cancellationToken).ConfigureAwait(false);
		await client.SchemaAsync(ns, TpufSchemaSettings.Patch(metadata, settings), cancellationToken).ConfigureAwait(false);
		_metadata = null;
	}

	private static async Task<string> FingerprintAsync(TpufTarget target, IReadOnlyList<SearchRequest> probes, CancellationToken cancellationToken)
	{
		var parts = new List<string>();
		foreach (var probe in probes)
		{
			var outcome = await target.SearchAsync(probe, cancellationToken).ConfigureAwait(false);
			parts.Add(
				string.Join(
					",",
					outcome.Hits.Select(h => h.Id + "@" + (h.Score is { } v ? v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) : ""))
				)
			);
		}

		return string.Join("|", parts);
	}

	/// <inheritdoc />
	public async Task<IReadOnlyList<Hit>> LookupAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
	{
		if (ids.Count == 0)
			return [];
		var body = new JsonObject
		{
			["rank_by"] = new JsonArray("id", "asc"),
			["filters"] = await IdFilterAsync(ids, cancellationToken).ConfigureAwait(false),
			["limit"] = ids.Count,
			["include_attributes"] = new JsonArray([.. Attributes().Select(a => (JsonNode)JsonValue.Create(a))]),
		};
		var response = await client.QueryAsync(ns, body, cancellationToken).ConfigureAwait(false);
		return ToHits(Rows(response), int.MaxValue);
	}

	/// <inheritdoc />
	public async Task<string?> DescribeIndexAsync(CancellationToken cancellationToken) =>
		TpufIndexSummary.Summarize(ns, await MetadataAsync(cancellationToken).ConfigureAwait(false));

	/// <inheritdoc />
	public async Task<ScoreBreakdown> BreakdownAsync(string requestJson, IReadOnlyList<string> docIds, CancellationToken cancellationToken)
	{
		var request = JsonNode.Parse(requestJson) ?? throw new FormatException("The request is empty.");
		if (RankBy.FusionOf(request) is { } fusion)
			return await FusedBreakdownAsync(request, fusion, docIds, cancellationToken).ConfigureAwait(false);
		if (RankBy.VectorLeaf(request) is { } vector)
			return await VectorBreakdownAsync(request, vector, docIds, cancellationToken).ConfigureAwait(false);
		List<string> notes = [];
		var clauses = RankBy.Clauses(request);
		var total = RankBy.Total(request);
		if (clauses.Count == 0)
			notes.Add("the request has no BM25 clause, no single vector clause and no RRF fusion, so there is no score to take apart");
		else if (request["queries"] is not null)
			notes.Add("the request has several queries without rerank_by RRF; each BM25 clause is scored on its own and the lists are not fused");

		var idFilter = await IdFilterAsync(docIds, cancellationToken).ConfigureAwait(false);
		var computed = new JsonObject();
		for (var i = 0; i < clauses.Count; i++)
			computed[$"c{i}"] = clauses[i].Expression.DeepClone();
		if (total is not null)
			computed["total"] = total.DeepClone();
		var scoring = new JsonObject
		{
			["rank_by"] = new JsonArray("id", "asc"),
			["filters"] = idFilter,
			// no include_attributes: Turbopuffer always returns the id, and asking for it again returns the key twice
			["limit"] = docIds.Count,
		};
		if (computed.Count > 0)
			scoring["compute_attributes"] = computed;

		JsonObject? found = null;
		try
		{
			found = await client.QueryAsync(ns, scoring, cancellationToken).ConfigureAwait(false) as JsonObject;
		}
		catch (HttpRequestException e)
		{
			notes.Add("the score call failed: " + e.Message);
		}

		var passing = await PassingFiltersAsync(request, idFilter, notes, cancellationToken).ConfigureAwait(false);
		var rows = found is null ? [] : Rows(found).OfType<JsonObject>().ToList();
		List<BreakdownDoc> docs = [];
		foreach (var id in docIds)
		{
			var row = rows.FirstOrDefault(r => JsonHits.Scalar(r["id"]) == id);
			var inNamespace = row is not null;
			docs.Add(new BreakdownDoc(
				id,
				inNamespace,
				passing is null || passing.Contains(id),
				Value(row, "total"),
				[.. Enumerable.Range(0, clauses.Count).Select(i => Value(row, $"c{i}"))]
			));
		}

		string? plan = null;
		try
		{
			plan = (await client.ExplainQueryAsync(ns, request, cancellationToken).ConfigureAwait(false)).TrimEnd();
		}
		catch (HttpRequestException e)
		{
			notes.Add("explain_query gave no plan: " + e.Message);
		}

		return new ScoreBreakdown([.. clauses.Select(c => c.Label)], docs, plan, notes);
	}

	/// <summary>
	/// A request of several queries fused with RRF. Turbopuffer fuses ranks, not scores, so the breakdown runs each query on its own and takes each document's
	/// rank in it. A document's score is the sum of <c>weight / (rank constant + rank)</c> over the queries it appears in, which is what Turbopuffer returns.
	/// </summary>
	private async Task<ScoreBreakdown> FusedBreakdownAsync(JsonNode request, Fusion fusion, IReadOnlyList<string> docIds, CancellationToken cancellationToken)
	{
		const int DefaultDepth = 100;
		List<string> notes = [];
		var queries = RankBy.Subqueries(request);
		var labels = queries.Select((q, i) => $"q{i + 1} {RankBy.Describe(q)}{(fusion.Weight(i) == 1.0 ? "" : $" x{fusion.Weight(i)}")}").ToList();
		var ranks = new List<Dictionary<string, int>>();
		var depths = new List<int>();
		for (var i = 0; i < queries.Count; i++)
		{
			var body = (JsonObject)queries[i].DeepClone();
			// the id comes back on its own; asking for it too returns the key twice
			body.Remove("include_attributes");
			body.Remove("exclude_attributes");
			var depth = body["limit"] is JsonValue l && l.TryGetValue<int>(out var n) ? n : DefaultDepth;
			body["limit"] = depth;
			depths.Add(depth);
			var order = new Dictionary<string, int>(StringComparer.Ordinal);
			try
			{
				var response = await client.QueryAsync(ns, body, cancellationToken).ConfigureAwait(false);
				foreach (var row in Rows(response))
				{
					if (JsonHits.Scalar(row["id"]) is { } id)
						order.TryAdd(id, order.Count + 1);
				}
			}
			catch (HttpRequestException e)
			{
				notes.Add($"{labels[i]} failed, so its ranks are missing: {e.Message}");
			}

			ranks.Add(order);
		}

		var idFilter = await IdFilterAsync(docIds, cancellationToken).ConfigureAwait(false);
		var existing = await ExistingIdsAsync(idFilter, docIds.Count, notes, cancellationToken).ConfigureAwait(false);
		var passing = await PassingFiltersAsync(request, idFilter, notes, cancellationToken).ConfigureAwait(false);
		List<BreakdownDoc> docs = [];
		foreach (var id in docIds)
		{
			var parts = ranks.Select((r, i) => r.TryGetValue(id, out var rank) ? fusion.Weight(i) / (fusion.RankConstant + rank) : 0.0).ToList();
			docs.Add(new BreakdownDoc(
				id,
				existing?.Contains(id) ?? true,
				passing is null || passing.Contains(id),
				parts.Sum(),
				[.. parts.Select(p => (double?)p)]
			));
			notes.Add(
				$"{id}: " + string.Join(
					", ",
					ranks.Select((r, i) => r.TryGetValue(id, out var rank) ? $"{labels[i]} rank {rank}" : $"{labels[i]} not in its top {depths[i]}")
				)
			);
		}

		notes.Insert(0, $"RRF fuses ranks, not scores: each clause shows weight / ({fusion.RankConstant} + rank), and the total is their sum");
		var plan = new List<string>();
		for (var i = 0; i < queries.Count; i++)
		{
			try
			{
				plan.Add($"{labels[i]}:\n" + (await client.ExplainQueryAsync(ns, queries[i], cancellationToken).ConfigureAwait(false)).TrimEnd());
			}
			catch (HttpRequestException e)
			{
				notes.Add($"explain_query gave no plan for {labels[i]}: {e.Message}");
			}
		}

		return new ScoreBreakdown(labels, docs, plan.Count == 0 ? null : string.Join("\n\n", plan), notes);
	}

	/// <summary>
	/// A request that is one vector clause. The score is the distance Turbopuffer returns in <c>$dist</c>, which is smaller for a closer document, so the table
	/// shows its negative: a bigger number is better, as with BM25 and RRF.
	/// </summary>
	private async Task<ScoreBreakdown> VectorBreakdownAsync(
		JsonNode request,
		JsonArray vector,
		IReadOnlyList<string> docIds,
		CancellationToken cancellationToken
	)
	{
		List<string> notes = ["the score is the negative of the distance Turbopuffer returns, so a bigger number is closer"];
		var label = $"{RankBy.Describe(request)} (-distance)";
		var idFilter = await IdFilterAsync(docIds, cancellationToken).ConfigureAwait(false);
		var body = new JsonObject { ["rank_by"] = vector.DeepClone(), ["filters"] = idFilter, ["limit"] = docIds.Count };
		var distances = new Dictionary<string, double>(StringComparer.Ordinal);
		try
		{
			foreach (var row in Rows(await client.QueryAsync(ns, body, cancellationToken).ConfigureAwait(false)))
			{
				if (JsonHits.Scalar(row["id"]) is { } id && row["$dist"] is JsonValue d && d.TryGetValue<double>(out var distance))
					distances[id] = distance;
			}
		}
		catch (HttpRequestException e)
		{
			notes.Add("the score call failed: " + e.Message);
		}

		var passing = await PassingFiltersAsync(request, idFilter, notes, cancellationToken).ConfigureAwait(false);
		var docs = docIds.Select(
			id => distances.TryGetValue(id, out var d)
				? new BreakdownDoc(id, true, passing is null || passing.Contains(id), -d, [-d])
				: new BreakdownDoc(id, false, passing is null || passing.Contains(id), null, [null])
		).ToList();
		string? plan = null;
		try
		{
			plan = (await client.ExplainQueryAsync(ns, request, cancellationToken).ConfigureAwait(false)).TrimEnd();
		}
		catch (HttpRequestException e)
		{
			notes.Add("explain_query gave no plan: " + e.Message);
		}

		return new ScoreBreakdown([label], docs, plan, notes);
	}

	/// <summary>The ids among <paramref name="idFilter"/> that exist in the namespace, or null when the call failed (then every id is assumed to exist).</summary>
	private async Task<HashSet<string>?> ExistingIdsAsync(JsonNode idFilter, int count, List<string> notes, CancellationToken cancellationToken)
	{
		var body = new JsonObject { ["rank_by"] = new JsonArray("id", "asc"), ["filters"] = idFilter, ["limit"] = count };
		try
		{
			return [.. Rows(await client.QueryAsync(ns, body, cancellationToken).ConfigureAwait(false)).Select(r => JsonHits.Scalar(r["id"])).OfType<string>()];
		}
		catch (HttpRequestException e)
		{
			notes.Add("the existence check failed: " + e.Message);
			return null;
		}
	}

	/// <summary>The ids of the documents that pass the filters of the request, or null when it has none (every document passes).</summary>
	private async Task<HashSet<string>?> PassingFiltersAsync(JsonNode request, JsonNode idFilter, List<string> notes, CancellationToken cancellationToken)
	{
		var filters = request["filters"] ?? request["queries"]?[0]?["filters"];
		if (filters is null)
			return null;
		var body = new JsonObject
		{
			["rank_by"] = new JsonArray("id", "asc"),
			["filters"] = new JsonArray("And", new JsonArray(filters.DeepClone(), idFilter.DeepClone())),
			["limit"] = 1000,
		};
		try
		{
			var response = await client.QueryAsync(ns, body, cancellationToken).ConfigureAwait(false);
			return [.. Rows(response).Select(r => JsonHits.Scalar(r?["id"])).OfType<string>()];
		}
		catch (HttpRequestException e)
		{
			notes.Add("the filter check failed, so every document is assumed to pass the filters: " + e.Message);
			return null;
		}
	}

	private static double? Value(JsonObject? row, string key) => row?[key] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

	/// <inheritdoc />
	/// <remarks>
	/// Turbopuffer answers a namespace with no vectors with a recall of 0 and no approximate results, which reads as a broken index. So the schema is checked first.
	/// The endpoint samples stored vectors and refuses a <c>rank_by</c> with <c>Embed</c>, so this measures the index, not the target's own request.
	/// </remarks>
	public async Task<AnnRecall> MeasureRecallAsync(int searches, int topK, CancellationToken cancellationToken)
	{
		var metadata = await MetadataAsync(cancellationToken).ConfigureAwait(false);
		if (!TpufIndexSummary.Attributes(metadata).Any(a => a.Vector))
			throw new InvalidOperationException($"The namespace '{ns}' has no attribute with an ANN index, so there is no approximate search to measure.");
		var reply = await client.RecallAsync(ns, new JsonObject { ["num"] = searches, ["top_k"] = topK }, cancellationToken).ConfigureAwait(false);

		double Number(string key) =>
			reply[key] is JsonValue v && v.TryGetValue<double>(out var d) ? d : throw new InvalidOperationException($"The recall answer has no number '{key}'.");

		return new AnnRecall(searches, topK, Number("avg_recall"), Number("avg_exhaustive_count"), Number("avg_ann_count"));
	}

	private async Task<JsonNode> MetadataAsync(CancellationToken cancellationToken)
	{
		_metadata ??= client.MetadataAsync(ns, cancellationToken);
		try
		{
			return await _metadata.ConfigureAwait(false);
		}
		catch (HttpRequestException)
		{
			_metadata = null;
			throw;
		}
	}

	/// <summary>An <c>id In [...]</c> filter that writes each id as the type the namespace's id attribute has.</summary>
	private async Task<JsonNode> IdFilterAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
	{
		var type = "string";
		try
		{
			type = TpufIndexSummary.IdType(await MetadataAsync(cancellationToken).ConfigureAwait(false));
		}
		catch (HttpRequestException)
		{
			// the schema is a courtesy: without it the ids are sent as text
		}

		var values = new JsonArray();
		foreach (var id in ids)
		{
			if (type == "uint")
			{
				if (ulong.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
					values.Add((JsonNode)JsonValue.Create(number));
			}
			else
				values.Add((JsonNode)JsonValue.Create(id));
		}

		return new JsonArray("id", "In", values);
	}

	/// <summary>The attributes a hit needs: the title and text fields, and the id when it is an attribute other than <c>id</c>.</summary>
	private List<string> Attributes()
	{
		List<string> attributes = [];
		foreach (var field in new[] { fields.Id, fields.Title }.Concat(fields.Text))
		{
			if (field is { Length: > 0 } && field is not ("_id" or "id") && !attributes.Contains(field))
				attributes.Add(field);
		}

		return attributes;
	}

	/// <summary>The rows of a response. A multi-query response has one list for each query; this reads one list as it is and fuses several with reciprocal rank fusion.</summary>
	private static List<JsonNode> Rows(JsonNode response)
	{
		if (response["rows"] is JsonArray rows)
			return [.. rows.OfType<JsonNode>()];
		if (response["results"] is not JsonArray results)
			return [];
		var lists = results.Select(r => (r?["rows"] as JsonArray)?.OfType<JsonNode>().ToList() ?? []).ToList();
		return lists.Count == 1 ? lists[0] : Fuse(lists);
	}

	/// <summary>Reciprocal rank fusion of ranked lists: each document scores the sum of 1 / (60 + rank). The fused score goes in <c>$dist</c>.</summary>
	private static List<JsonNode> Fuse(List<List<JsonNode>> lists)
	{
		Dictionary<string, (JsonObject Row, double Score, int First)> fused = [with(StringComparer.Ordinal)];
		var order = 0;
		foreach (var list in lists)
		{
			for (var rank = 0; rank < list.Count; rank++)
			{
				if (list[rank] is not JsonObject row || JsonHits.Scalar(row["id"]) is not { } id)
					continue;
				var gain = 1.0 / (RrfK + rank + 1);
				fused[id] = fused.TryGetValue(id, out var seen) ? (seen.Row, seen.Score + gain, seen.First) : ((JsonObject)row.DeepClone(), gain, order++);
			}
		}

		return [
			.. fused
				.Values
				.OrderByDescending(f => f.Score)
				.ThenBy(f => f.First)
				.Select(f =>
				{
					f.Row["$dist"] = f.Score;
					return (JsonNode)f.Row;
				})
		];
	}

	/// <inheritdoc />
	public async Task<DocSample> SampleAsync(int count, CancellationToken cancellationToken)
	{
		var metadata = await MetadataAsync(cancellationToken).ConfigureAwait(false);
		var total = TpufIndexSummary.RowCount(metadata) ?? 0;
		var attributes = Attributes();

		JsonArray Include() => [.. attributes.Select(a => (JsonNode)JsonValue.Create(a))];

		async Task<List<JsonNode>> Ask(JsonNode? filters, int limit)
		{
			var body = new JsonObject { ["rank_by"] = new JsonArray("id", "asc"), ["limit"] = limit, ["include_attributes"] = Include() };
			if (filters is not null)
				body["filters"] = filters;
			return Rows(await client.QueryAsync(ns, body, cancellationToken).ConfigureAwait(false));
		}

		// a sample of the first rows by id is one corner of the index. With numeric ids the probes are spread from the lowest to the highest id,
		// and each takes the next document at or after its point, so the same index gives the same sample.
		if (TpufIndexSummary.IdType(metadata) == "uint" && total > count)
		{
			var first = (await Ask(null, 1).ConfigureAwait(false)).FirstOrDefault();
			var lastBody = new JsonObject { ["rank_by"] = new JsonArray("id", "desc"), ["limit"] = 1, ["include_attributes"] = Include() };
			var last = Rows(await client.QueryAsync(ns, lastBody, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
			if (
				first is not null && last is not null && ulong.TryParse(JsonHits.Scalar(first["id"]), out var low) && ulong.TryParse(
					JsonHits.Scalar(last["id"]),
					out var high
				) && high > low
			)
			{
				var points = Enumerable.Range(0, count).Select(i => low + (ulong)((double)(high - low) * i / count)).Distinct().ToList();
				using var gate = new SemaphoreSlim(8);
				var found = await Task.WhenAll(points.Select(async point =>
				{
					await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
					try
					{
						return (await Ask(new JsonArray("id", "Gte", (JsonNode)JsonValue.Create(point)), 1).ConfigureAwait(false)).FirstOrDefault();
					}
					finally
					{
						gate.Release();
					}
				})).ConfigureAwait(false);
				var distinct = found.OfType<JsonNode>().GroupBy(r => JsonHits.Scalar(r["id"])).Select(g => g.First()).ToList();
				return new DocSample(ToHits(distinct, int.MaxValue), total);
			}
		}

		return new DocSample(ToHits(await Ask(null, count).ConfigureAwait(false), count), total);
	}

	private List<Hit> ToHits(List<JsonNode> rows, int size)
	{
		List<Hit> hits = [];
		foreach (var row in rows)
		{
			if (row is JsonObject obj && obj["_id"] is null && obj["id"] is not null)
				obj["_id"] = JsonValue.Create(JsonHits.Scalar(obj["id"]));
			var score = row["$dist"] is JsonValue v && v.TryGetValue<double>(out var d) ? d : (double?)null;
			if (fields.ToHit(row, score) is { } hit)
				hits.Add(hit);
			if (hits.Count == size)
				break;
		}

		return hits;
	}

	/// <inheritdoc />
	public ValueTask DisposeAsync()
	{
		if (OwnsClient)
			client.Dispose();
		return ValueTask.CompletedTask;
	}
}
