namespace Nullean.Judy.Running;

/// <summary>Builds the <see cref="RunOptions.Presence"/> function from a target that can look documents up by id.</summary>
public static class DocPresence
{
	/// <summary>How many ids one lookup carries.</summary>
	public const int ChunkSize = 500;

	/// <summary>A presence function that asks <paramref name="lookup"/> for the ids in chunks and returns those found.</summary>
	public static Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlySet<string>>> For(IDocLookup lookup) =>
		async (ids, cancellationToken) =>
		{
			HashSet<string> found = [with(StringComparer.Ordinal)];
			foreach (var chunk in ids.Chunk(ChunkSize))
			{
				foreach (var hit in await lookup.LookupAsync(chunk, cancellationToken).ConfigureAwait(false))
					found.Add(hit.Id);
			}

			return found;
		};
}
