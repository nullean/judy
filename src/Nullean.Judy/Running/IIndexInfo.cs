namespace Nullean.Judy.Running;

/// <summary>A target that can describe the index it searches (field types, analyzers, settings), so an advisor can see how text is indexed.</summary>
public interface IIndexInfo
{
	/// <summary>A compact text summary of the mapping and the settings that affect relevance, or null when the target does not know its index.</summary>
	Task<string?> DescribeIndexAsync(CancellationToken cancellationToken);
}
