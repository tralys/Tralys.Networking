namespace Tralys.Networking;

internal readonly record struct Interval(long Start, long End)
{
    public long Length => End - Start;
}
