namespace CopilotWorkspaces.Core;

public sealed class BlockHeightIndex
{
    private readonly double[] _heights;
    private readonly double[] _tree;

    public BlockHeightIndex(IEnumerable<double> heights)
    {
        _heights = heights.ToArray();
        _tree = new double[_heights.Length + 1];
        for (var i = 0; i < _heights.Length; i++)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_heights[i]);
            if (!double.IsFinite(_heights[i]))
            {
                throw new ArgumentOutOfRangeException(nameof(heights));
            }

            Add(i, _heights[i]);
        }
    }

    public int Count => _heights.Length;
    public double TotalHeight => GetTop(Count);
    public double this[int index] => _heights[index];

    public double GetTop(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(index, Count);
        var total = 0d;
        for (var i = index; i > 0; i -= i & -i)
        {
            total += _tree[i];
        }

        return total;
    }

    public void SetHeight(int index, double height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!double.IsFinite(height))
        {
            throw new ArgumentOutOfRangeException(nameof(height));
        }

        var delta = height - _heights[index];
        _heights[index] = height;
        Add(index, delta);
    }

    public int FindBlock(double offset)
    {
        if (Count == 0)
        {
            return -1;
        }

        var index = 0;
        var sum = 0d;
        for (var step = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Count);
             step > 0; step >>= 1)
        {
            var next = index + step;
            if (next <= Count && sum + _tree[next] <= offset)
            {
                sum += _tree[next];
                index = next;
            }
        }

        return Math.Min(index, Count - 1);
    }

    private void Add(int index, double delta)
    {
        for (var i = index + 1; i < _tree.Length; i += i & -i)
        {
            _tree[i] += delta;
        }
    }
}
