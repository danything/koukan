using System.Runtime.InteropServices;

namespace Koukan.Dhcp;

/// <summary>Linux の libc (glibc) の呼び出し。AF_PACKET と netlink は .NET の Socket で扱えないので直に使う</summary>
internal static unsafe partial class Libc
{
    const string Lib = "libc.so.6";

    public const int AfInet = 2;
    public const int AfNetlink = 16;
    public const int AfPacket = 17;
    public const int SockDgram = 2;
    public const int SockRaw = 3;
    public const int SockCloexec = 0x80000;
    public const short PollIn = 1;
    public const int Eintr = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [LibraryImport(Lib, EntryPoint = "socket", SetLastError = true)]
    public static partial int Socket(int domain, int type, int protocol);

    [LibraryImport(Lib, EntryPoint = "bind", SetLastError = true)]
    public static partial int Bind(int fd, byte* addr, int len);

    [LibraryImport(Lib, EntryPoint = "sendto", SetLastError = true)]
    public static partial nint SendTo(int fd, byte* buf, nuint len, int flags, byte* addr, int addrLen);

    [LibraryImport(Lib, EntryPoint = "recv", SetLastError = true)]
    public static partial nint Recv(int fd, byte* buf, nuint len, int flags);

    [LibraryImport(Lib, EntryPoint = "poll", SetLastError = true)]
    public static partial int Poll(PollFd* fds, nuint count, int timeoutMs);

    [LibraryImport(Lib, EntryPoint = "close", SetLastError = true)]
    public static partial int Close(int fd);

    [LibraryImport(Lib, EntryPoint = "if_nametoindex", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial uint IfNameToIndex(string name);

    public static int Bind(int fd, ReadOnlySpan<byte> addr)
    {
        fixed (byte* p = addr) return Bind(fd, p, addr.Length);
    }

    public static nint SendTo(int fd, ReadOnlySpan<byte> buf, ReadOnlySpan<byte> addr)
    {
        fixed (byte* b = buf)
        fixed (byte* a = addr)
            return SendTo(fd, b, (nuint)buf.Length, 0, a, addr.Length);
    }

    public static nint Recv(int fd, Span<byte> buf)
    {
        fixed (byte* b = buf) return Recv(fd, b, (nuint)buf.Length, 0);
    }

    public static IOException Error(string what) => new($"{what} に失敗しました (errno {Marshal.GetLastPInvokeError()})");

    /// <summary>読めるまで待つ。読めれば true、時間切れは false</summary>
    public static bool WaitReadable(int fd, int timeoutMs)
    {
        var p = new PollFd { Fd = fd, Events = PollIn };
        var n = Poll(&p, 1, timeoutMs);
        if (n < 0 && Marshal.GetLastPInvokeError() != Eintr) throw Error("poll");
        return n > 0;
    }
}
