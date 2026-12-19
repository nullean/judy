namespace Nullean.Judy.Running;

/// <summary>A sample of the documents of an index, and how many documents it holds.</summary>
/// <param name="Docs">The sampled documents, with the title and text the <c>docs:</c> mapping reads.</param>
/// <param name="Total">The number of documents in the index, or an estimate.</param>
public sealed record DocSample(IReadOnlyList<Hit> Docs, long Total);

/// <summary>A target that can read a spread of its own documents, so a model can write queries about them.</summary>
public interface IDocSample
{
	/// <summary>Reads about <paramref name="count"/> documents spread across the index. The same index gives the same sample.</summary>
	Task<DocSample> SampleAsync(int count, CancellationToken cancellationToken);
}
