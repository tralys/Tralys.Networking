namespace Tralys.Networking.Paths;

// Remembers challenges long after they were given up on: an answer proves the path however late it comes.
[FramePath]
internal sealed class ChallengeBook(EntropySource entropy)
{
    const int Kept = 96;

    readonly Entry[] entries = new Entry[Kept];
    int next;

    public long Add(Route path, bool isFull, long now)
    {
        Span<byte> drawn = stackalloc byte[8];
        entropy(drawn);
        var data = BitConverter.ToInt64(drawn);
        entries[next] = new Entry
        {
            Data = data,
            Path = path,
            SentAt = now,
            IsFull = isFull,
            IsOpen = true,
        };
        next = (next + 1) % Kept;
        return data;
    }

    public bool TryAnswer(long data, out Route path, out long sentAt, out bool isFull)
    {
        foreach (ref var entry in entries.AsSpan())
        {
            if (!entry.IsOpen || entry.Data != data)
                continue;
            entry.IsOpen = false;
            (path, sentAt, isFull) = (entry.Path, entry.SentAt, entry.IsFull);
            return true;
        }
        path = default;
        sentAt = 0;
        isFull = false;
        return false;
    }

    struct Entry
    {
        public Route Path;
        public long Data;
        public long SentAt;
        public bool IsFull;
        public bool IsOpen;
    }
}
