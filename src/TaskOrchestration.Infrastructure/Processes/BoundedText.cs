using System.Text;

namespace TaskOrchestration.Infrastructure.Processes;

internal sealed class BoundedText(int capacity)
{
    private readonly StringBuilder buffer = new();
    public bool Truncated { get; private set; }

    public void Append(ReadOnlySpan<char> value)
    {
        lock (buffer)
        {
            if (value.Length >= capacity)
            {
                Truncated |= value.Length > capacity || buffer.Length > 0;
                buffer.Clear().Append(value[^capacity..]);
                return;
            }
            var excess = buffer.Length + value.Length - capacity;
            if (excess > 0) { buffer.Remove(0, excess); Truncated = true; }
            buffer.Append(value);
        }
    }

    public override string ToString() { lock (buffer) return buffer.ToString(); }

    public async Task DrainAsync(StreamReader reader, CancellationToken cancellationToken = default)
    {
        var chars = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(chars.AsMemory(), cancellationToken)) > 0)
            Append(chars.AsSpan(0, count));
    }
}
