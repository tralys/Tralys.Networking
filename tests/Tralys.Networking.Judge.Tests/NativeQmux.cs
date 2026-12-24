using System.Runtime.InteropServices;

namespace Tralys.Networking.Judge.Tests;

static unsafe partial class NativeQmux
{
    const string Library = "qmux";

    [LibraryImport(Library, EntryPoint = "qmux_new")]
    public static partial nint New(
        int server,
        ulong window,
        delegate* unmanaged<nint, ulong, byte*, nuint, int> received,
        nint user
    );

    [LibraryImport(Library, EntryPoint = "qmux_free")]
    public static partial void Free(nint qmux);

    [LibraryImport(Library, EntryPoint = "qmux_offer")]
    public static partial void Offer(nint qmux, byte* stream, ulong available);

    [LibraryImport(Library, EntryPoint = "qmux_write")]
    public static partial long Write(nint qmux, byte* record, ulong now);

    [LibraryImport(Library, EntryPoint = "qmux_close")]
    public static partial long Close(nint qmux, byte* record, ulong code, ulong now);

    [LibraryImport(Library, EntryPoint = "qmux_read")]
    public static partial int Read(nint qmux, byte* bytes, ulong length, ulong now);

    [LibraryImport(Library, EntryPoint = "qmux_is_draining")]
    public static partial int IsDraining(int error);

    [LibraryImport(Library, EntryPoint = "qmux_close_code")]
    public static partial ulong CloseCode(int error);

    [LibraryImport(Library, EntryPoint = "qmux_error")]
    public static partial nint Error(int code);
}
