namespace System.Collections.Generic;

/// <summary>
/// Several threads may use it at the same time. Some packages have classes in the namespaces
/// of .NET as well.
/// </summary>
public sealed class LockedNumbers : ICollection<int>
{
    private readonly List<int> _numbers = new();

    public int Count => _numbers.Count;

    public bool IsReadOnly => false;

    public void Add(int item)
    {
        lock (_numbers)
        {
            _numbers.Add(item);
        }
    }

    public void Clear() => throw new NotSupportedException();

    public bool Contains(int item) => throw new NotSupportedException();

    public void CopyTo(int[] array, int arrayIndex) => throw new NotSupportedException();

    public bool Remove(int item) => throw new NotSupportedException();

    public IEnumerator<int> GetEnumerator() => throw new NotSupportedException();

    IEnumerator IEnumerable.GetEnumerator() => throw new NotSupportedException();
}
