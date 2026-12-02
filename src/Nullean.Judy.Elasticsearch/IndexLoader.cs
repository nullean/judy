using System.Text;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Elasticsearch;

/// <summary>Creates an index and fills it from bulk lines (an action line, then a document line, for each document).</summary>
public static class IndexLoader
{
	/// <summary>The mappings for the WANDS products. The optional <c>product_semantic</c> field is fed from the name, class and description.</summary>
	/// <param name="semantic">Whether to add the <c>semantic_text</c> field, which runs inference over every product when it is loaded.</param>
	/// <param name="inferenceId">The inference endpoint for it, or null for the cluster's default.</param>
	public static JsonObject WandsMappings(bool semantic, string? inferenceId)
	{
		JsonObject Text(bool copy) => copy && semantic ? new() { ["type"] = "text", ["copy_to"] = "product_semantic" } : new() { ["type"] = "text" };

		var properties = new JsonObject
		{
			["product_id"] = new JsonObject { ["type"] = "keyword" },
			["product_name"] = Text(true),
			["product_class"] = Text(true),
			["category_hierarchy"] = Text(false),
			["product_description"] = Text(true),
			["product_features"] = Text(false),
		};
		if (semantic)
		{
			var field = new JsonObject { ["type"] = "semantic_text" };
			if (inferenceId is not null)
				field["inference_id"] = inferenceId;
			properties["product_semantic"] = field;
		}

		return new JsonObject { ["mappings"] = new JsonObject { ["properties"] = properties } };
	}

	/// <summary>Creates <paramref name="index"/> with <paramref name="body"/> (its mappings and settings) and loads the documents.</summary>
	/// <param name="client">The cluster.</param>
	/// <param name="index">The index to create.</param>
	/// <param name="body">The create-index request body.</param>
	/// <param name="bulkLines">Alternating action and document lines.</param>
	/// <param name="recreate">Delete the index first when it exists. Without it, an existing index is an error.</param>
	/// <param name="batchDocuments">How many documents go in one bulk request.</param>
	/// <param name="progress">Called with the number of documents loaded so far.</param>
	/// <param name="cancellationToken">Cancels the load.</param>
	/// <returns>The number of documents loaded.</returns>
	/// <exception cref="InvalidOperationException">The index exists and <paramref name="recreate"/> is off, or Elasticsearch rejected documents.</exception>
	public static async Task<int> LoadAsync(
		EsClient client,
		string index,
		JsonObject body,
		IEnumerable<string> bulkLines,
		bool recreate,
		int batchDocuments,
		Action<int>? progress,
		CancellationToken cancellationToken
	)
	{
		var path = "/" + Uri.EscapeDataString(index);
		if (await client.ExistsAsync(path, cancellationToken).ConfigureAwait(false))
		{
			if (!recreate)
				throw new InvalidOperationException($"The index '{index}' already exists. Use another --index, or --recreate to delete it and load again.");
			await client.DeleteAsync(path, cancellationToken).ConfigureAwait(false);
		}

		await client.PutAsync(path, body, cancellationToken).ConfigureAwait(false);

		var loaded = 0;
		var batch = new StringBuilder();
		var inBatch = 0;
		var pending = new List<string>(2);

		async Task Flush()
		{
			if (inBatch == 0)
				return;
			var response = await client.PostNdjsonAsync(path + "/_bulk", batch.ToString(), cancellationToken).ConfigureAwait(false);
			if (response["errors"]?.GetValue<bool>() == true)
			{
				var failed = response["items"]?.AsArray().Select(i => i?["index"]).FirstOrDefault(i => i?["error"] is not null);
				var reason = failed?["error"]?["reason"]?.GetValue<string>() ?? "unknown";
				var id = failed?["_id"]?.GetValue<string>() ?? "?";
				throw new InvalidOperationException($"Elasticsearch rejected documents in '{index}'; the first, {id}, because: {reason}");
			}

			loaded += inBatch;
			batch.Clear();
			inBatch = 0;
			progress?.Invoke(loaded);
		}

		foreach (var line in bulkLines)
		{
			pending.Add(line);
			if (pending.Count < 2)
				continue;
			batch.Append(pending[0]).Append('\n').Append(pending[1]).Append('\n');
			pending.Clear();
			if (++inBatch >= batchDocuments)
				await Flush().ConfigureAwait(false);
		}

		await Flush().ConfigureAwait(false);
		await client.PostEmptyAsync(path + "/_refresh", cancellationToken).ConfigureAwait(false);
		return loaded;
	}
}
