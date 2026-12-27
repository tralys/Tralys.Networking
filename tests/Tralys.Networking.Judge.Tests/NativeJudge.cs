using System.Runtime.InteropServices;

namespace Tralys.Networking.Judge.Tests;

static unsafe partial class NativeJudge
{
    const string Library = "judge";

    [StructLayout(LayoutKind.Sequential)]
    public struct Calls
    {
        public delegate* unmanaged<nint, byte*, byte*, nuint, byte*, byte*, nuint, int> Seal;
        public delegate* unmanaged<nint, byte*, byte*, nuint, byte*, byte*, nuint, int> Open;
        public delegate* unmanaged<nint, int, byte*, byte*, int> Mask;
        public delegate* unmanaged<nint, byte*, nuint, void> Random;
        public delegate* unmanaged<nint, ulong, byte*, nuint, int> Received;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Setup
    {
        public int Server;
        public fixed byte ServerId[8];
        public fixed byte SendVector[12];
        public fixed byte ReceiveVector[12];
        public fixed byte ServerToken[16];
        public ulong Window;
        public ulong PeerWindow;
        public ulong Now;
        public ulong PeerIds;
    }

    [LibraryImport(Library, EntryPoint = "judge_new")]
    public static partial nint New(Setup* setup, Calls* calls, nint user);

    [LibraryImport(Library, EntryPoint = "judge_free")]
    public static partial void Free(nint judge);

    [LibraryImport(Library, EntryPoint = "judge_offer")]
    public static partial void Offer(nint judge, byte* stream, ulong available);

    [LibraryImport(Library, EntryPoint = "judge_write")]
    public static partial long Write(nint judge, byte* packet, int* path, ulong now);

    [LibraryImport(Library, EntryPoint = "judge_read")]
    public static partial int Read(nint judge, byte* packet, ulong length, int path, ulong now);

    [LibraryImport(Library, EntryPoint = "judge_give")]
    public static partial int Give(nint judge, ulong sequence, byte* id, byte* token);

    [LibraryImport(Library, EntryPoint = "judge_move")]
    public static partial int Move(nint judge, int path, ulong now);

    [LibraryImport(Library, EntryPoint = "judge_is_draining")]
    public static partial int IsDraining(nint judge);

    [LibraryImport(Library, EntryPoint = "judge_reset")]
    public static partial long WriteReset(
        byte* packet,
        ulong length,
        byte* token,
        byte* random,
        ulong randomLength
    );

    [LibraryImport(Library, EntryPoint = "judge_close_code")]
    public static partial ulong CloseCode(int error);

    [LibraryImport(Library, EntryPoint = "judge_expiry")]
    public static partial ulong Expiry(nint judge);

    [LibraryImport(Library, EntryPoint = "judge_expire")]
    public static partial int Expire(nint judge, ulong now);

    [LibraryImport(Library, EntryPoint = "judge_error")]
    public static partial nint Error(int code);
}
