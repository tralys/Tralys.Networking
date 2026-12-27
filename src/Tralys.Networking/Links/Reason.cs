using System.Globalization;

namespace Tralys.Networking.Links;

// Why a login failed, for a person to read.
internal static class Reason
{
    public const string NoAnswer = "no answer in time";
    public const string HungUp = "the server hung up without saying why";
    public const string NotOurs = "what answered does not speak this protocol";
    public const string Forgotten = "the server no longer knows of this login";

    const int MostChars = 200;

    // The outer exceptions of TLS and HTTP say only that something below them failed.
    public static string Of(Exception failed)
    {
        var said = failed.Message;
        while (failed.InnerException is { } inner)
        {
            failed = inner;
            if (failed.Message.Length > 0)
                said = failed.Message;
        }
        // It may quote the other side, which could forge a line of a log.
        return string.Concat(said.Take(MostChars).Select(one => IsPlain(one) ? one : '?'));
    }

    static bool IsPlain(char one) =>
        char.GetUnicodeCategory(one)
            is not (
                UnicodeCategory.Control
                or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator
            );
}
