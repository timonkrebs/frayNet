using System.Text;

namespace Fray.TargetLibrary;

/// <summary>Several threads may write at the same time, but not do anything else.</summary>
public sealed class LockedBuffer : MemoryStream
{
    public override void Write(byte[] buffer, int offset, int count)
    {
        lock (this)
        {
            base.Write(buffer, offset, count);
        }
    }
}

public sealed class CountingWriter : TextWriter
{
    public int Count { get; private set; }

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value) => Count++;
}
