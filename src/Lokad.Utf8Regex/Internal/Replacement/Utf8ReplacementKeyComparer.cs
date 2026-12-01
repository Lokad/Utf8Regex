namespace Lokad.Utf8Regex.Internal.Replacement;

internal sealed class Utf8ReplacementKeyComparer : IEqualityComparer<byte[]>
{
    internal static readonly Utf8ReplacementKeyComparer Instance = new();
    public bool Equals(byte[]? left, byte[]? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Length != right.Length) return false;
        for (var offset = 0; offset < left.Length;)
        {
            var count = Math.Min(2048, left.Length - offset);
            Utf8ConstructionScope.Checkpoint();
            if (!left.AsSpan(offset, count).SequenceEqual(right.AsSpan(offset, count))) return false;
            offset += count;
        }
        return true;
    }
    public int GetHashCode(byte[] bytes)
    {
        var hash = new HashCode();
        for (var offset = 0; offset < bytes.Length;)
        {
            var count = Math.Min(2048, bytes.Length - offset);
            Utf8ConstructionScope.Checkpoint();
            hash.AddBytes(bytes.AsSpan(offset, count)); offset += count;
        }
        return hash.ToHashCode();
    }
}
