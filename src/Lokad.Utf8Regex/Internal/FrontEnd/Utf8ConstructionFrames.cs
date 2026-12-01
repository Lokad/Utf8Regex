namespace Lokad.Utf8Regex.Internal.FrontEnd;

/// <summary>Construction-owned value frames. Depth admission precedes descriptor
/// or array acquisition; disposal unwinds live depth.
/// Frames borrow referenced payloads, whose consumers retain independent loans.</summary>
internal readonly struct Utf8ConstructionFrames<T>(Utf8ConstructionBuffer<T> frames, Utf8ConstructionBudget budget) : IDisposable
{
    internal static Utf8ConstructionFrames<T> Create(Utf8ConstructionBudget owner, T root, int initialCapacity = 1)
    {
        var slots = owner.Reserved;
        var bytes = owner.ReservedBytes;
        var depth = owner.Depth;
        owner.EnterDepth();
        Utf8ConstructionBuffer<T>? storage = null;
        try
        {
            storage = Utf8ConstructionBuffer<T>.Create(owner);
            if (initialCapacity > 1 && owner.AvailableArrayCapacity<T>() >= initialCapacity)
                storage.EnsureCapacity(initialCapacity);
            storage.Push(root);
            return new(storage, owner);
        }
        catch
        {
            storage?.Dispose();
            owner.LeaveDepth();
            owner.Rollback(slots, bytes, depth);
            throw;
        }
    }

    internal int Count => frames.Count;
    internal int Capacity => frames.Capacity;
    internal T this[int index] { get => frames[index]; set => frames[index] = value; }
    internal ref T Peek() => ref frames.Peek();

    internal void Push(T child, int knownCapacity = 0)
    {
        budget.EnterDepth();
        try
        {
            if (knownCapacity > frames.Capacity && budget.AvailableArrayCapacity<T>() >= knownCapacity)
                frames.EnsureCapacity(knownCapacity);
            frames.Push(child);
        }
        catch { budget.LeaveDepth(); throw; }
    }

    internal void Pop()
    {
        frames.Pop();
        budget.LeaveDepth();
    }

    public void Dispose()
    {
        while (frames.Count != 0) Pop();
        frames.Dispose();
    }
}
