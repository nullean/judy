namespace Nullean.Judy.Running;

/// <summary>A target that can fetch documents by id, so judy can show the text of judged documents the search did not return.</summary>
public interface IDocLookup
{
	/// <summary>Fetches documents by the id field; ids that match nothing are left out.</summary>
	Task<IReadOnlyList<Hit>> LookupAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken);
}
