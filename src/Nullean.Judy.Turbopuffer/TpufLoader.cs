using System.Text.Json.Nodes;

namespace Nullean.Judy.Turbopuffer;

/// <summary>Creates a namespace and fills it with rows, for example the WANDS products.</summary>
public static class TpufLoader
{
	/// <summary>The schema for the WANDS products: a full-text attribute for each text field, with Turbopuffer's defaults (no stemming, no stop words).</summary>
	public static JsonObject WandsSchema()
	{
		var schema = new JsonObject();
		foreach (var name in new[] { "product_name", "product_class", "category_hierarchy", "product_description", "product_features" })
			schema[name] = new JsonObject { ["type"] = "string", ["full_text_search"] = true };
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
	/// <returns>The number of rows written, and whether the index was up to date at the end.</returns>
	/// <exception cref="InvalidOperationException">The namespace exists and <paramref name="recreate"/> is off.</exception>
	public static async Task<(int Loaded, bool Indexed)> LoadAsync(
		TpufClient client,
		string ns,
		JsonObject? schema,
		IEnumerable<JsonObject> rows,
		bool recreate,
		int batchRows,
		Action<int>? progress,
		TimeSpan indexWait,
		CancellationToken cancellationToken
	)
	{
		if (await client.ExistsAsync(ns, cancellationToken).ConfigureAwait(false))
		{
			if (!recreate)
				throw new InvalidOperationException($"The namespace '{ns}' already exists. Use another --index, or --recreate to delete it and load again.");
			await client.DeleteNamespaceAsync(ns, cancellationToken).ConfigureAwait(false);
		}

		var loaded = 0;
		var first = true;
		foreach (var batch in rows.Chunk(batchRows))
		{
			var body = new JsonObject { ["upsert_rows"] = new JsonArray([.. batch.Select(r => (JsonNode)r)]) };
			if (first && schema is not null)
				body["schema"] = schema.DeepClone();
			first = false;
			await client.WriteAsync(ns, body, cancellationToken).ConfigureAwait(false);
			loaded += batch.Length;
			progress?.Invoke(loaded);
		}

		return (loaded, await WaitForIndexAsync(client, ns, indexWait, cancellationToken).ConfigureAwait(false));
	}

	private static async Task<bool> WaitForIndexAsync(TpufClient client, string ns, TimeSpan wait, CancellationToken cancellationToken)
	{
		var deadline = DateTime.UtcNow + wait;
		while (true)
		{
			var metadata = await client.MetadataAsync(ns, cancellationToken).ConfigureAwait(false);
			// a namespace that does not report an index status has nothing to wait for
			if (metadata["index"]?["status"]?.GetValue<string>() is null or "up-to-date")
				return true;
			if (DateTime.UtcNow >= deadline)
				return false;
			await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
		}
	}
}
