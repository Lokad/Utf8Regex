using Lokad.Utf8Regex.Internal.Execution;
using Lokad.Utf8Regex.Internal.Search;

namespace Lokad.Utf8Regex.Internal.FrontEnd;

/// <summary>Every possible match starts with a member of a returned family.
/// Complete means the family also spells the entire consumed fragment: only
/// complete fragments can acquire a following concatenated suffix. Alternation
/// retains every branch, including stopped branches. Trees remain in logical
/// subject order for both execution directions. Indexed pattern ropes borrow text or byte literals; only final UTF-8
/// prefixes are materialized, without an intermediate UTF-16 prefix.</summary>
internal static class Utf8OwnedPrefixFamilies
{
    private const int MaxProductMembers = 16;
    private const int MaxClassMembers = 256;

    private readonly record struct Family(int Start, int Count, bool Complete);
    private readonly record struct Part(int Left, int Right, object? Source, int Scalar,
        int ByteLength, int ScalarLength, int SourceLength = 0);
    private readonly record struct Frame(Utf8TreeNode Node, int Next, Family Accumulated, int BaseScalars,
        Utf8ConstructionBuffer<int>? UnionMembers);

    internal static byte[][]? Find(Utf8TreeNode root, RegexOptions options, Utf8ConstructionBudget? budget)
    {
        using var scope = budget is null ? Utf8ConstructionScope.Enter() : null;
        budget ??= scope!.Budget;
        var slots = budget.Reserved;
        var bytes = budget.ReservedBytes;
        var depth = budget.Depth;
        byte[][]? prefixes = null;
        try
        {
            if (!budget.HasActiveCheckpoint &&
                root is { Kind: Utf8TreeNodeKind.Concatenate, Children: Utf8TreeNode[] children } &&
                children is [var assertion, var atom, ..] && IsEmptyPrefix(assertion.Kind) &&
                IsStoppedClass(atom, limitUnfoldedProduct: (options & RegexOptions.IgnoreCase) == 0))
            {
                // This flat prefix stops at its first atom. The enclosing
                // rollback keeps the two depth admissions of the usual walk.
                budget.EnterDepth();
                budget.EnterDepth();
                return null;
            }
            prefixes = FindCore(root, options, budget);
            if (prefixes is not null) scope?.Complete();
            return prefixes;
        }
        finally
        {
            // Declined or interrupted analysis publishes no loans.
            if (prefixes is null && scope is null) budget.Rollback(slots, bytes, depth);
        }
    }

    private static byte[][]? FindCore(Utf8TreeNode body, RegexOptions options, Utf8ConstructionBudget budget)
    {
        var topFold = (options & RegexOptions.IgnoreCase) != 0;
        if (body is { Kind: Utf8TreeNodeKind.Alternate, ChildCount: > 0 } &&
            body.Child(0) is { Kind: Utf8TreeNodeKind.Concatenate, ChildCount: > 0 } firstBranch &&
            IsStoppedClass(firstBranch.Child(0), limitUnfoldedProduct: !topFold))
        {
            // The first branch cannot supply a nonempty prefix. Admit the
            // alternation frame and branch path without allocating union scratch.
            budget.EnterDepth();
            budget.Checkpoint();
            return FindStoppedPrefix(budget, null);
        }
        if (body.Kind == Utf8TreeNodeKind.Set)
        {
            // Outside an alternation, a prefix needs two scalars. A single
            // class cannot meet that minimum, even if its ranges enumerate.
            budget.EnterDepth();
            budget.Checkpoint();
            return null;
        }
        if (body is { Kind: Utf8TreeNodeKind.Concatenate, ChildCount: > 0 })
        {
            var first = body.Child(0);
            if (IsStoppedClass(first, limitUnfoldedProduct: !topFold)) return FindStoppedPrefix(budget, null);
            if (Transparent(first) && first.ChildCount == 1 && IsStoppedClass(first.Child(0)))
                return FindStoppedPrefix(budget, null, wrappedClass: true);
            // This sequence cannot reach the two-scalar prefix minimum.
            if (first.Kind == Utf8TreeNodeKind.One && body.ChildCount > 1 && IsStoppedClass(body.Child(1)))
                return FindStoppedPrefix(budget, null);
            if (first is { Kind: Utf8TreeNodeKind.Multi, MatchCaseInsensitive: false,
                    LiteralUtf8: { Length: > 0 } literal } && body.ChildCount > 1 && IsStoppedClass(body.Child(1)))
                return FindStoppedPrefix(budget, literal);
            if (IsEmptyPrefix(first.Kind) && StartsWithStoppedClass(body, !topFold, budget))
                return null;
        }
        using var frames = Utf8ConstructionFrames<Frame>.Create(budget, new(body, -1, default, 0, null));
        using var parts = Utf8ConstructionBuffer<Part>.Create(budget);
        using var families = Utf8ConstructionBuffer<int>.Create(budget);
        parts.Add(default); // Empty pattern fragment, shared by every empty family.
        families.Add(0);
        var empty = new Family(0, 1, true);
        var unrepresentable = false;
        try
        {
            var unionRoot = body;
            while (Transparent(unionRoot) && unionRoot.ChildCount == 1)
            {
                budget.Checkpoint();
                unionRoot = unionRoot.Child(0);
            }
            var result = empty;
            var haveResult = false;
            while (frames.Count != 0)
            {
                budget.Checkpoint();
                var index = frames.Count - 1;
                var frame = frames[index];
                var node = frame.Node;
                if (!haveResult)
                {
                    while (Transparent(node) && node.ChildCount == 1)
                    {
                        budget.Checkpoint();
                        node = node.Child(0);
                    }
                    frame = frame with { Node = node };
                    var repeat = node.Kind is Utf8TreeNodeKind.Loop or Utf8TreeNodeKind.Lazyloop;
                    if (repeat && node.M == 0 && node.N == 0)
                        result = empty;
                    else if (repeat && node.ChildCount == 1 || Composite(node))
                    {
                        if (node.ChildCount == 0) result = empty;
                        else
                        {
                            frames[index] = frame with { Next = 1,
                                Accumulated = node.Kind == Utf8TreeNodeKind.Alternate ? new(0, 0, true) : empty,
                                UnionMembers = node.Kind == Utf8TreeNodeKind.Alternate ? Utf8ConstructionBuffer<int>.Create(budget) : null };
                            frames.Push(new(node.Child(0), -1, default, frame.BaseScalars, null));
                            continue;
                        }
                    }
                    else if (node.Kind == Utf8TreeNodeKind.Set)
                    {
                        var maxClassMembers = MaxClassMembers;
                        if (!topFold && index > 0 && frames[index - 1] is
                            { Node.Kind: Utf8TreeNodeKind.Concatenate, Accumulated.Count: > 0 } parent)
                            maxClassMembers = MaxProductMembers / parent.Accumulated.Count;
                        result = Class(node, maxClassMembers);
                    }
                    else result = Leaf(node, frame.BaseScalars);
                    // This branch has no preceding bytes and cannot acquire a
                    // suffix. Any enclosing alternative must keep it, so the
                    // final family cannot meet even the one-scalar minimum.
                    if (frame.BaseScalars == 0 && result is { Start: 0, Count: 1, Complete: false }) return null;
                    frames.Pop();
                    haveResult = true;
                    continue;
                }

                if (node.Kind is Utf8TreeNodeKind.Loop or Utf8TreeNodeKind.Lazyloop)
                {
                    result = Repeat(result, node.M, node.N, frame.BaseScalars);
                    if (frame.BaseScalars == 0 && result is { Start: 0, Count: 1, Complete: false }) return null;
                    frames.Pop();
                    continue;
                }
                var union = node.Kind == Utf8TreeNodeKind.Alternate;
                var accumulated = union ? AppendUnion(frame, result) : Product(frame.Accumulated, result);
                // A stopped concatenation already covers every remaining suffix.
                // A stopped alternative never permits dropping another branch.
                if (!union && !accumulated.Complete || frame.Next == node.ChildCount)
                {
                    result = union ? FinishUnion(frame, accumulated) : accumulated;
                    frames.Pop();
                    continue;
                }
                frames[index] = frame with { Next = frame.Next + 1, Accumulated = accumulated };
                var preceding = union ? frame.BaseScalars : Saturate((long)frame.BaseScalars + MaximumLength(accumulated));
                frames.Push(new(node.Child(frame.Next), -1, default, preceding, null));
                haveResult = false;
            }

            if (unrepresentable || result.Count == 0) return null;
            var minimum = unionRoot.Kind == Utf8TreeNodeKind.Alternate ? 1 : 2;
            for (var index = 0; index < result.Count; index++)
            {
                budget.Checkpoint();
                if (GetPart(families[result.Start + index]).ScalarLength < minimum) return null;
            }
            var output = budget.AllocateArray<byte[]>(result.Count, false);
            for (var index = 0; index < result.Count; index++)
            {
                budget.Checkpoint();
                output[index] = Render(families[result.Start + index]);
            }
            return output;
        }
        finally
        {
            // Frames own their union scratch. Unwind it before frame/depth and
            // scope rollback, including failures midway through final copying.
            for (var index = frames.Count - 1; index >= 0; index--) frames[index].UnionMembers?.Dispose();
        }

        Family AppendUnion(Frame frame, Family right)
        {
            var members = frame.UnionMembers ?? throw new InvalidOperationException("Union scratch is missing.");
            for (var index = 0; index < right.Count; index++)
            {
                budget.Checkpoint();
                members.Add(families[right.Start + index]);
            }
            return new(0, members.Count, frame.Accumulated.Complete && right.Complete);
        }

        Family FinishUnion(Frame frame, Family accumulated)
        {
            var members = frame.UnionMembers ?? throw new InvalidOperationException("Union scratch is missing.");
            var start = families.Count;
            for (var index = 0; index < members.Count; index++)
            {
                budget.Checkpoint();
                families.Add(members[index]);
            }
            members.Dispose();
            return new(start, accumulated.Count, accumulated.Complete);
        }

        Family One(int part)
        {
            budget.Checkpoint();
            var start = families.Count;
            families.Add(part);
            return new(start, 1, true);
        }

        int ScalarPart(int scalar)
        {
            budget.Checkpoint();
            // A negative ID carries one ASCII scalar directly. Stored parts
            // still represent wider scalars, borrowed ranges and joins.
            if ((uint)scalar < 128) return ~scalar;
            var result = parts.Count;
            parts.Add(new(0, 0, null, scalar, new Rune(scalar).Utf8SequenceLength, 1));
            return result;
        }

        Part GetPart(int id) => id < 0 ? new(0, 0, null, ~id, 1, 1) : parts[id];

        int SourcePart(object source, int sourceLength, int scalarLength, int byteLength)
        {
            budget.Checkpoint();
            var result = parts.Count;
            parts.Add(new(0, 0, source, 0, byteLength, scalarLength, sourceLength));
            return result;
        }

        int Join(int left, int right)
        {
            budget.Checkpoint();
            if (left == 0) return right;
            if (right == 0) return left;
            var leftPart = GetPart(left);
            var rightPart = GetPart(right);
            var scalarLength = (long)leftPart.ScalarLength + rightPart.ScalarLength;
            var byteLength = (long)leftPart.ByteLength + rightPart.ByteLength;
            // An unrepresentable optional proof must not replace the owned VM.
            if (byteLength > int.MaxValue || scalarLength > int.MaxValue) { unrepresentable = true; return 0; }
            var result = parts.Count;
            parts.Add(new(left, right, null, 0, (int)byteLength, (int)scalarLength));
            return result;
        }

        Family Product(Family left, Family right)
        {
            budget.Checkpoint();
            if ((long)left.Count * right.Count > MaxProductMembers) return left with { Complete = false };
            // Families are append-only. An empty operand contributes no
            // new parts and preserves the other operand's member ordering.
            if (left is { Start: 0, Count: 1 }) return right with { Complete = left.Complete && right.Complete };
            if (right is { Start: 0, Count: 1 }) return left with { Complete = left.Complete && right.Complete };
            var start = families.Count;
            for (var r = 0; r < right.Count; r++)
            for (var l = 0; l < left.Count; l++)
            {
                budget.Checkpoint();
                families.Add(Join(families[left.Start + l], families[right.Start + r]));
            }
            return new(start, left.Count * right.Count, left.Complete && right.Complete);
        }

        Family Union(Family left, Family right)
        {
            budget.Checkpoint();
            if (left.Count == 0) return right;
            var start = families.Count;
            for (var index = 0; index < left.Count; index++)
            {
                budget.Checkpoint();
                families.Add(families[left.Start + index]);
            }
            for (var index = 0; index < right.Count; index++)
            {
                budget.Checkpoint();
                families.Add(families[right.Start + index]);
            }
            return new(start, left.Count + right.Count, left.Complete && right.Complete);
        }

        int MaximumLength(Family family)
        {
            var maximum = 0;
            for (var index = 0; index < family.Count; index++)
            {
                budget.Checkpoint();
                maximum = Math.Max(maximum, GetPart(families[family.Start + index]).ScalarLength);
            }
            return maximum;
        }

        bool AsciiFiber(int value, RegexOptions lexicalOptions)
        {
            if ((uint)value >= 128) return false;
            var last = (lexicalOptions & RegexOptions.CultureInvariant) != 0 ? 0 : 2;
            for (var behavior = 0; behavior <= last; behavior++)
            {
                budget.Checkpoint();
                foreach (var equivalent in Utf8SliceCaseEquivalences.GetEquivalents((char)value, (Utf8ScalarCaseBehavior)behavior))
                {
                    budget.Checkpoint();
                    if (equivalent >= 128) return false;
                }
            }
            return true;
        }

        Family Literal(int value, bool fold, RegexOptions lexicalOptions)
        {
            if (!Rune.IsValid(value) || fold && !AsciiFiber(value, lexicalOptions)) return empty with { Complete = false };
            if (!fold || topFold) return One(ScalarPart(value));
            var lower = (int)AsciiSearch.FoldCase((byte)value);
            var first = One(ScalarPart(lower));
            return lower is >= 'a' and <= 'z' ? Union(first, One(ScalarPart(lower - 32))) : first;
        }

        Family Class(Utf8TreeNode node, int maxClassMembers = MaxClassMembers)
        {
            var ranges = GetPlainClassRanges(node);
            if (ranges.IsEmpty) return empty with { Complete = false };
            var count = 0;
            for (var index = 0; index < ranges.Length; index += 2)
            {
                budget.Checkpoint();
                var low = ranges[index]; var high = ranges[index + 1];
                if (low < 0 || high > 0x110000 || low >= high) return empty with { Complete = false };
                var valid = CountScalars(low, high);
                // An unfolded interval has distinct members even if other intervals overlap it.
                // If it cannot fit the parent's product, the stopped empty suffix keeps the same covering prefix.
                if (valid > MaxClassMembers - count || valid > maxClassMembers) return empty with { Complete = false };
                count += valid;
                if (topFold && high > 128) return empty with { Complete = false };
                if (node.MatchCaseInsensitive)
                    for (var value = low; value < high; value++)
                        if (!AsciiFiber(value, node.Options)) return empty with { Complete = false };
            }
            if (ranges.Length == 2 && !topFold && !node.MatchCaseInsensitive)
            {
                // Every valid scalar needs a family entry. Only wider scalars
                // need storage in the part buffer.
                var asciiCount = Math.Max(0, Math.Min(ranges[1], 128) - ranges[0]);
                parts.EnsureCapacity(checked(parts.Count + count - asciiCount));
                families.EnsureCapacity(checked(families.Count + count));
            }
            var start = families.Count;
            ulong seenLow = 0, seenHigh = 0;
            for (var index = 0; index < ranges.Length; index += 2)
            for (var value = ranges[index]; value < ranges[index + 1]; value++)
            {
                budget.Checkpoint();
                if (value is >= 0xd800 and < 0xe000) { value = Math.Min(ranges[index + 1], 0xe000) - 1; continue; }
                var member = topFold ? AsciiSearch.FoldCase((byte)value) : value;
                AddMember(member);
                if (!topFold && node.MatchCaseInsensitive)
                {
                    var lower = (int)AsciiSearch.FoldCase((byte)value);
                    AddMember(lower);
                    if (lower is >= 'a' and <= 'z') AddMember(lower - 32);
                }
            }
            var added = families.Count - start;
            return added == 0 ? empty with { Complete = false } : new(start, added, true);

            void AddMember(int value)
            {
                if (value < 128)
                {
                    var bit = 1UL << (value & 63);
                    if (value < 64) { if ((seenLow & bit) != 0) return; seenLow |= bit; }
                    else { if ((seenHigh & bit) != 0) return; seenHigh |= bit; }
                }
                families.Add(ScalarPart(value));
            }
        }

        Family Text(Utf8TreeNode node)
        {
            if (node.IsSourceAsciiLiteral)
                return One(SourcePart(node, node.N, node.N, node.N));
            var native = node.LiteralUtf8;
            var text = node.Str;
            var length = native?.Length ?? text?.Length ?? 0;
            if (length == 0) return empty;
            var scalars = 0;
            var bytes = 0;
            for (var offset = 0; offset < length; scalars++)
            {
                budget.Checkpoint();
                Rune scalar; int consumed;
                var status = native is not null
                    ? Rune.DecodeFromUtf8(native.AsSpan(offset), out scalar, out consumed)
                    : Rune.DecodeFromUtf16(text.AsSpan(offset), out scalar, out consumed);
                if (status != System.Buffers.OperationStatus.Done ||
                    node.MatchCaseInsensitive && !AsciiFiber(scalar.Value, node.Options)) return empty with { Complete = false };
                offset += consumed;
                bytes = checked(bytes + scalar.Utf8SequenceLength);
            }
            if (!node.MatchCaseInsensitive || topFold)
                return One(SourcePart((object?)native ?? text!, length, scalars, bytes));
            var result = empty;
            // Fiber admission above proved every folded source scalar ASCII.
            for (var offset = 0; offset < length; offset++)
            {
                budget.Checkpoint();
                result = Product(result, Literal(native is not null ? native[offset] : text![offset], true, node.Options));
                if (!result.Complete) break;
            }
            return result;
        }

        int Clip(int rootPart, int maximum)
        {
            if (GetPart(rootPart).ScalarLength <= maximum) return rootPart;
            using var pending = Utf8ConstructionFrames<int>.Create(budget, rootPart);
            var result = 0;
            while (pending.Count != 0 && maximum > 0)
            {
                budget.Checkpoint();
                var id = pending[pending.Count - 1];
                pending.Pop();
                var part = GetPart(id);
                if (part.Left != 0 || part.Right != 0)
                {
                    pending.Push(part.Right); pending.Push(part.Left); continue;
                }
                if (part.ScalarLength > maximum && part.Source is { } source)
                {
                    if (source is Utf8TreeNode)
                    {
                        result = Join(result, SourcePart(source, maximum, maximum, maximum));
                        break;
                    }
                    var offset = 0;
                    var bytes = 0;
                    for (var index = 0; index < maximum; index++)
                    {
                        budget.Checkpoint();
                        Rune scalar; int consumed;
                        if (source is byte[] native) _ = Rune.DecodeFromUtf8(native.AsSpan(offset), out scalar, out consumed);
                        else _ = Rune.DecodeFromUtf16(((string)source).AsSpan(offset), out scalar, out consumed);
                        offset += consumed;
                        bytes += scalar.Utf8SequenceLength;
                    }
                    id = SourcePart(source, offset, maximum, bytes);
                    part = GetPart(id);
                }
                result = Join(result, id);
                maximum -= part.ScalarLength;
            }
            return result;
        }

        Family Repeat(Family factor, int minimum, int maximum, int preceding)
        {
            if (minimum == 0 && maximum == 0) return empty;
            if (minimum < 0 || maximum < minimum || minimum == 0) return empty with { Complete = false };
            if (!factor.Complete) return factor;
            if (MaximumLength(factor) == 0) return empty;
            var result = empty;
            var complete = true;
            for (var repeat = 0; repeat < minimum; repeat++)
            {
                budget.Checkpoint();
                var room = Math.Max(0, 8 - Math.Min(8, preceding) - MaximumLength(result));
                if (room == 0) return result with { Complete = false };
                var start = families.Count;
                for (var index = 0; index < factor.Count; index++)
                {
                    budget.Checkpoint();
                    var id = families[factor.Start + index];
                    complete &= GetPart(id).ScalarLength <= room;
                    families.Add(Clip(id, room));
                }
                result = Product(result, new(start, factor.Count, complete));
                if (!result.Complete) return result;
            }
            return result with { Complete = minimum == maximum };
        }

        Family Leaf(Utf8TreeNode node, int preceding) => node.Kind switch
        {
            Utf8TreeNodeKind.One => Literal(node.Ch, node.MatchCaseInsensitive, node.Options),
            Utf8TreeNodeKind.Multi => Text(node),
            Utf8TreeNodeKind.Oneloop or Utf8TreeNodeKind.Onelazy =>
                node.M == 0 && node.N == 0 ? empty : Repeat(Literal(node.Ch, node.MatchCaseInsensitive, node.Options), node.M, node.N, preceding),
            // Every required iteration must fit the product even when starting
            // from the empty prefix. An optional repeat proves no literal.
            Utf8TreeNodeKind.Setloop or Utf8TreeNodeKind.Setlazy =>
                node.M == 0 ? empty with { Complete = node.N == 0 } :
                    Repeat(Class(node, !topFold && !node.MatchCaseInsensitive ? MaxProductMembers : MaxClassMembers),
                        node.M, node.N, preceding),
            _ when IsEmptyPrefix(node.Kind) => empty,
            _ => empty with { Complete = false },
        };

        byte[] Render(int rootPart)
        {
            var root = GetPart(rootPart);
            // A whole native leaf already owns the exact bytes the prefix needs.
            if (root is { Left: 0, Right: 0, Source: byte[] native } &&
                root.SourceLength == native.Length && root.ByteLength == native.Length)
            {
                budget.Checkpoint();
                return native;
            }

            var bytes = budget.AllocateArray<byte>(root.ByteLength, false);
            if (root.Left == 0 && root.Right == 0)
            {
                budget.Checkpoint();
                WriteLeaf(root, bytes);
                return bytes;
            }

            // Each part already knows its byte extent. Write leaf children
            // straight to their offsets and defer only compound siblings.
            Utf8ConstructionFrames<(int Part, int Offset)>? pending = null;
            var part = root;
            var offset = 0;
            try
            {
                while (true)
                {
                    budget.Checkpoint();
                    if (part.Left == 0)
                    {
                        WriteLeaf(part, bytes.AsSpan(offset));
                        if (pending is not { Count: > 0 } frames) return bytes;
                        var next = frames.Peek();
                        frames.Pop();
                        part = GetPart(next.Part);
                        offset = next.Offset;
                        continue;
                    }

                    var left = GetPart(part.Left);
                    var right = GetPart(part.Right);
                    var middle = offset + left.ByteLength;
                    if (right.Left == 0)
                    {
                        WriteLeaf(right, bytes.AsSpan(middle));
                        part = left;
                        continue;
                    }
                    if (left.Left == 0)
                    {
                        WriteLeaf(left, bytes.AsSpan(offset));
                        part = right;
                        offset = middle;
                        continue;
                    }

                    // Continuing with the smaller compound child halves the
                    // remaining extent for every new pending frame.
                    var deferRight = left.ByteLength <= right.ByteLength;
                    var deferred = deferRight ? (part.Right, middle) : (part.Left, offset);
                    if (pending is { } existing) existing.Push(deferred);
                    else pending = Utf8ConstructionFrames<(int Part, int Offset)>.Create(budget, deferred);
                    part = deferRight ? left : right;
                    if (!deferRight) offset = middle;
                }
            }
            finally { pending?.Dispose(); }
        }

        static void WriteLeaf(Part part, Span<byte> destination)
        {
            if (part.Source is byte[] native) native.AsSpan(0, part.SourceLength).CopyTo(destination);
            else if (part.Source is string text) _ = Encoding.UTF8.GetBytes(text.AsSpan(0, part.SourceLength), destination);
            else if (part.Source is Utf8TreeNode node) _ = Encoding.UTF8.GetBytes(node.LiteralText.Span[..part.SourceLength], destination);
            else if (part.ScalarLength != 0) _ = new Rune(part.Scalar).EncodeToUtf8(destination);
        }
    }

    private static bool StartsWithStoppedClass(Utf8TreeNode node, bool limitUnfoldedProduct, Utf8ConstructionBudget budget)
    {
        // A stopped class before any consuming atom leaves an empty prefix.
        // Follow only the mandatory sequence, skipping complete empty leaves.
        var savedDepth = budget.Depth;
        var concatenationChild = false;
        budget.EnterDepth();
        try
        {
            while (true)
            {
                budget.Checkpoint();
                if (Transparent(node) && node.ChildCount == 1)
                {
                    node = node.Child(0);
                    continue;
                }
                if (node.Kind == Utf8TreeNodeKind.Concatenate)
                {
                    var index = 0;
                    while (index < node.ChildCount && IsEmptyPrefix(node.Child(index).Kind))
                    {
                        budget.Checkpoint();
                        index++;
                    }
                    if (index == node.ChildCount) return false;
                    budget.EnterDepth();
                    concatenationChild = true;
                    node = node.Child(index);
                    continue;
                }
                if (node.Kind is Utf8TreeNodeKind.Loop or Utf8TreeNodeKind.Lazyloop &&
                    node.M > 0 && node.ChildCount == 1)
                {
                    budget.EnterDepth();
                    concatenationChild = false;
                    node = node.Child(0);
                    continue;
                }
                // Empty concatenation prefixes have one member. The general
                // class walk applies the 16-member product limit at that frame.
                return IsStoppedClass(node, limitUnfoldedProduct && concatenationChild);
            }
        }
        finally
        {
            while (budget.Depth > savedDepth) budget.LeaveDepth();
        }
    }

    private static bool IsEmptyPrefix(Utf8TreeNodeKind kind) =>
        kind is Utf8TreeNodeKind.Empty or Utf8TreeNodeKind.Beginning or Utf8TreeNodeKind.Bol or Utf8TreeNodeKind.Start or
            Utf8TreeNodeKind.End or Utf8TreeNodeKind.EndZ or Utf8TreeNodeKind.Eol or Utf8TreeNodeKind.Boundary or
            Utf8TreeNodeKind.NonBoundary or Utf8TreeNodeKind.ECMABoundary or Utf8TreeNodeKind.NonECMABoundary or
            Utf8TreeNodeKind.PositiveLookaround or Utf8TreeNodeKind.NegativeLookaround;

    internal static bool IsStoppedClass(Utf8TreeNode node, bool limitUnfoldedProduct = false)
    {
        if (node.Kind != Utf8TreeNodeKind.Set &&
            !(node.Kind is Utf8TreeNodeKind.Setloop or Utf8TreeNodeKind.Setlazy && (node.M != 0 || node.N != 0)))
            return false;
        var ranges = GetPlainClassRanges(node);
        if (ranges.IsEmpty) return true;
        if (!limitUnfoldedProduct || node.MatchCaseInsensitive) return false;

        // Any single interval exceeding the product bound stops expansion,
        // even when punctuation precedes it in a short class union.
        const int maxProbedEndpoints = 16;
        var end = Math.Min(ranges.Length, maxProbedEndpoints);
        for (var index = 0; index < end; index += 2)
        {
            var low = ranges[index];
            var high = ranges[index + 1];
            if (low >= 0 && high <= 0x110000 && CountScalars(low, high) > MaxProductMembers) return true;
        }
        return false;
    }

    private static int CountScalars(int low, int high) =>
        high - low - Math.Max(0, Math.Min(high, 0xe000) - Math.Max(low, 0xd800));

    private static byte[][]? FindStoppedPrefix(Utf8ConstructionBudget budget, byte[]? literal, bool wrappedClass = false)
    {
        // The class has an empty, incomplete prefix. Preserve the two live
        // traversal depths and the literal's scalar proof without scratch buffers.
        budget.EnterDepth();
        budget.Checkpoint();
        budget.EnterDepth();
        budget.Checkpoint();
        // The general walk unwraps a leading capture, group or atomic
        // wrapper in the same child frame.
        if (wrappedClass) budget.Checkpoint();
        if (literal is null) return null;

        var scalars = 0;
        for (var offset = 0; offset < literal.Length; scalars++)
        {
            budget.Checkpoint();
            if (Rune.DecodeFromUtf8(literal.AsSpan(offset), out _, out var consumed) != System.Buffers.OperationStatus.Done)
                return null;
            offset += consumed;
        }
        budget.LeaveDepth();
        budget.LeaveDepth();
        budget.Checkpoint();
        if (scalars < 2) return null;

        var output = budget.AllocateArray<byte[]>(1, false);
        budget.Checkpoint();
        output[0] = literal;
        return output;
    }

    private static ReadOnlySpan<int> GetPlainClassRanges(Utf8TreeNode node)
    {
        if (node.ScalarClass is not { } scalarClass) return default;
        var data = scalarClass.Data;
        if (data.Length < 3 || data[0] != 0 || data[2] != 0 || data[1] < 2 ||
            (data[1] & 1) != 0 || 3L + data[1] != data.Length) return default;
        return data[3..];
    }

    private static bool Transparent(Utf8TreeNode node) => node.Kind is Utf8TreeNodeKind.Capture or Utf8TreeNodeKind.Group or Utf8TreeNodeKind.Atomic;
    private static bool Composite(Utf8TreeNode node) => Transparent(node) || node.Kind is Utf8TreeNodeKind.Concatenate or Utf8TreeNodeKind.Alternate;
    private static int Saturate(long value) => value > int.MaxValue ? int.MaxValue : (int)value;
}
