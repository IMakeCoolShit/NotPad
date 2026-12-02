namespace NotPad.Core.Notes;

/// <summary>
/// Hands out the line indexes of one ascending candidate list, each at most once, nearest to a target first (tie: the
/// lower index).
/// </summary>
/// <remarks>
/// Used to move line functions onto lines with the same text or hash. A naive scan costs O(candidates) per claim, which is
/// quadratic over a note with thousands of identical lines. Here a binary search finds the target's place and two
/// skip-pointer forests (union-find with path halving) step over claimed candidates, so each claim is near-constant
/// amortised. A candidate another list already claimed (marked in the shared <c>claimed</c> array) is skipped the same way.
/// </remarks>
internal sealed class NearestUnclaimed
{
    private readonly List<int> _candidates;

    // _right[p] leads to the first position at or after p that may be unclaimed (Count = none);
    // _left[p + 1] to the last position at or before p that may be unclaimed (-1 = none), stored shifted by one.
    private readonly int[] _right;
    private readonly int[] _left;

    /// <param name="candidates">Line indexes in ascending order.</param>
    public NearestUnclaimed(List<int> candidates)
    {
        _candidates = candidates;
        _right = new int[candidates.Count + 1];
        _left = new int[candidates.Count + 1];
        for (var i = 0; i <= candidates.Count; i++)
        {
            _right[i] = i;
            _left[i] = i;
        }
    }

    /// <summary>Claims and returns the unclaimed candidate nearest <paramref name="target"/>, or -1 when none is left.</summary>
    /// <param name="claimed">Shared by every list over the same lines: read to skip, and set for the returned index.</param>
    public int Claim(int target, bool[] claimed)
    {
        var position = _candidates.BinarySearch(target);
        if (position < 0)
        {
            position = ~position;
        }

        var right = FindRight(position, claimed);
        var left = FindLeft(position - 1, claimed);
        int chosen;
        if (left < 0)
        {
            chosen = right;
        }
        else if (right >= _candidates.Count)
        {
            chosen = left;
        }
        else
        {
            chosen = target - _candidates[left] <= _candidates[right] - target ? left : right;
        }

        if (chosen < 0 || chosen >= _candidates.Count)
        {
            return -1;
        }

        Remove(chosen);
        var index = _candidates[chosen];
        claimed[index] = true;
        return index;
    }

    private int FindRight(int position, bool[] claimed)
    {
        while (true)
        {
            var root = position;
            while (_right[root] != root)
            {
                _right[root] = _right[_right[root]];
                root = _right[root];
            }

            if (root >= _candidates.Count || !claimed[_candidates[root]])
            {
                return root;
            }

            Remove(root);
            position = root + 1;
        }
    }

    private int FindLeft(int position, bool[] claimed)
    {
        while (true)
        {
            // Shifted by one so that -1 (none) has a slot.
            var root = position + 1;
            while (_left[root] != root)
            {
                _left[root] = _left[_left[root]];
                root = _left[root];
            }

            var found = root - 1;
            if (found < 0 || !claimed[_candidates[found]])
            {
                return found;
            }

            Remove(found);
            position = found - 1;
        }
    }

    private void Remove(int position)
    {
        _right[position] = position + 1;
        _left[position + 1] = position;
    }
}
