using System.Text.Json.Nodes;

namespace Nullean.Judy.Turbopuffer;

/// <summary>Creates a namespace and fills it with rows, for example the WANDS products.</summary>
public static class TpufLoader
{
	/// <summary>The metric the embedded attribute is compared by, which Turbopuffer requires on the write that creates a vector.</summary>
	public const string DistanceMetric = "cosine_distance";

	/// <summary>The schema for the WANDS products: a full-text attribute for each text field, with Turbopuffer's defaults (no stemming, no stop words).</summary>
	/// <param name="embedModel">A Turbopuffer embedding model, such as <c>nvidia/nemotron-3-embed-8b</c>. When set, the <c>product_semantic</c> attribute is embedded by Turbopuffer at write time.</param>
	public static JsonObject WandsSchema(string? embedModel = null)
	{
		var schema = new JsonObject();
		foreach (var name in new[] { "product_name", "product_class", "category_hierarchy", "product_description", "product_features" })
			schema[name] = new JsonObject { ["type"] = "string", ["full_text_search"] = true };
		if (embedModel is not null)
			// not filterable: Turbopuffer caps a filterable string at 4096 bytes, and long product descriptions exceed that
			schema["product_semantic"] = new JsonObject { ["type"] = "string", ["filterable"] = false, ["embed"] = embedModel };
		return schema;
	}

	/// <summary>Writes <paramref name="rows"/> to <paramref name="ns"/> in batches, the schema with the first batch, then waits for the index to catch up.</summary>
	/// <param name="client">The Turbopuffer region.</param>
	/// <param name="ns">The namespace to create.</param>
	/// <param name="schema">The attributes to declare, or null to let Turbopuffer infer them.</param>
	/// <param name="rows">The rows; each has an <c>id</c>.</param>
	/// <param name="recreate">Delete the namespace first when it exists. Without it, an existing namespace is an error.</param>
	/// <param name="batchRows">How many rows go in one write.</param>
	/// <param name="progress">Called with the number of rows written so far.</param>
	/// <param name="indexWait">How long to wait for the index to be up to date. Zero skips the wait.</param>
	/// <param name="cancellationToken">Cancels the load.</param>
	/// <param name="distanceMetric">Sent with the schema when it declares an embedded attribute; null for a namespace with no vectors.</param>
	/// <param name="retryDelay">The first wait before a write is retried after a 429 or a 5xx answer; each retry doubles it. Defaults to five seconds.</param>
	/// <returns>The number of rows written, whether the index was up to date at the end, and the tokens Turbopuffer reported embedding (0 without an embedded attribute).</returns>
	/// <exception cref="InvalidOperationException">The namespace exists and <paramref name="recreate"/> is off.</exception>
	public static async Task<(int Loaded, bool Indexed, long EmbeddingTokens)> LoadAsync(
		TpufClient client,
		string ns,
		JsonObject? schema,
		IEnumerable<JsonObject> rows,
		bool recreate,
		int batchRows,
		Action<int>? progress,
		TimeSpan indexWait,
		CancellationToken cancellationToken,
		string? distanceMetric = null,
		TimeSpan? retryDelay = null
	)
	{
		if (await client.ExistsAsync(ns, cancellationToken).ConfigureAwait(false))
		{
			if (!recreate)
				throw new InvalidOperationException($"The namespace '{ns}' already exists. Use another --index, or --recreate to delete it and load again.");
			await client.DeleteNamespaceAsync(ns, cancellationToken).ConfigureAwait(false);
		}

		var loaded = 0;
		long tokens = 0;
		var first = true;
		foreach (var batch in rows.Chunk(batchRows))
		{
			var body = new JsonObject { ["upsert_rows"] = new JsonArray([.. batch.Select(r => (JsonNode)r)]) };
			if (first && schema is not null)
			{
				body["schema"] = schema.DeepClone();
				if (distanceMetric is not null)
					body["distance_metric"] = distanceMetric;
			}

			first = false;
			var reply = await WriteWithRetryAsync(client, ns, body, retryDelay ?? TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
			tokens += EmbeddingTokens(reply);
			loaded += batch.Length;
			progress?.Invoke(loaded);
		}

		return (loaded, await WaitForIndexAsync(client, ns, indexWait, cancellationToken).ConfigureAwait(false), tokens);
	}

	/// <summary>Embedding is rate limited per organisation, so a 429 (or a 5xx) is waited out a few times before it fails the load.</summary>
	private static async Task<JsonNode> WriteWithRetryAsync(TpufClient client, string ns, JsonObject body, TimeSpan delay, CancellationToken cancellationToken)
	{
		for (var attempt = 1; ; attempt++)
		{
			try
			{
				return await client.WriteAsync(ns, body, cancellationToken).ConfigureAwait(false);
			}
			catch (HttpRequestException e) when (attempt < 6 && e.StatusCode is { } code && ((int)code == 429 || (int)code >= 500))
			{
				await Task.Delay(delay * Math.Pow(2, attempt - 1), cancellationToken).ConfigureAwait(false);
			}
		}
	}

	/// <summary>The tokens a write or a query reports having embedded, under <c>performance.embedding_tokens</c>. Zero when it reports none.</summary>
	private static long EmbeddingTokens(JsonNode reply) => reply["performance"]?["embedding_tokens"] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;

	private static async Task<bool> WaitForIndexAsync(TpufClient client, string ns, TimeSpan wait, CancellationToken cancellationToken)
	{
		var deadline = DateTime.UtcNow + wait;
		while (true)
		{
			try
			{
				var metadata = await client.MetadataAsync(ns, cancellationToken).ConfigureAwait(false);
				// a namespace that does not report an index status has nothing to wait for
				if (metadata["index"]?["status"]?.GetValue<string>() is null or "up-to-date")
					return true;
			}
			catch (HttpRequestException e) when (e.StatusCode is null || (int)e.StatusCode >= 500 || (int)e.StatusCode == 429)
			{
				// the rows are written; a blip while polling must not fail the load, so poll again until the deadline
			}

			if (DateTime.UtcNow >= deadline)
				return false;
			await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
		}
	}
}
