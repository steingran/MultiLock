using System.Globalization;

namespace MultiLock.ZooKeeper;

/// <summary>
/// Helpers for the ephemeral sequential nodes that the ZooKeeper providers create. The node names
/// have the form <c>{id}-{seq}</c>, where ZooKeeper adds the zero-padded <c>seq</c> suffix.
/// </summary>
internal static class ZooKeeperSequentialNode
{
    /// <summary>
    /// Extracts the ZooKeeper-assigned sequence number from a sequential node name of the form
    /// "{id}-{seq}". IDs may themselves contain hyphens, so take the suffix after the LAST hyphen.
    /// NumberStyles.None restricts the suffix to plain ASCII digits (no sign or whitespace),
    /// matching ZooKeeper's zero-padded suffix format exactly. Nodes whose suffix does not parse
    /// under those rules (unexpected foreign nodes) sort last so they can never displace a validly
    /// created node from its position.
    /// </summary>
    internal static long GetSequenceNumber(string nodeName)
    {
        int separatorIndex = nodeName.LastIndexOf('-');
        if (separatorIndex >= 0 && separatorIndex < nodeName.Length - 1
            && long.TryParse(
                nodeName.AsSpan(separatorIndex + 1),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out long sequence))
        {
            return sequence;
        }

        return long.MaxValue;
    }

    /// <summary>
    /// Orders node names by creation order: by sequence number, then by name so that the order is
    /// stable when foreign nodes without a valid sequence suffix are present.
    /// </summary>
    /// <remarks>
    /// Do not sort the full node names: the name starts with the participant or holder ID, so a
    /// lexicographic sort is dominated by the ID and does not reflect creation order.
    /// </remarks>
    internal static List<string> OrderByCreation(IEnumerable<string> nodeNames) =>
        nodeNames
            .OrderBy(GetSequenceNumber)
            .ThenBy(name => name, StringComparer.Ordinal)
            .ToList();
}
