using System.Runtime.InteropServices;

namespace Kestrel.Transport.IoUring.Native;

internal static partial class Libc
{
    [LibraryImport("libc", SetLastError = true)]
    internal static partial nint mmap(nint addr, nuint length, int prot, int flags, int fd, long offset);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int munmap(nint addr, nuint length);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int close(int fd);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int shutdown(int fd, int how);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int socket(int domain, int type, int protocol);

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int setsockopt(int sockfd, int level, int optname, nint optval, int optlen);

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial int connect(int sockfd, void* addr, uint addrlen);

    /// <summary>
    /// Disconnects a TCP socket (<c>connect</c> with <c>AF_UNSPEC</c>): the peer gets a reset at once and pending requests
    /// complete, whoever else holds a reference to the socket.
    /// </summary>
    internal static unsafe int Disconnect(int socketFd)
    {
        ulong* unspecified = stackalloc ulong[2] { 0, 0 }; // struct sockaddr, sa_family 0 = AF_UNSPEC
        return connect(socketFd, unspecified, 16);
    }

    /// <summary>Makes the last close of the socket reset the connection.</summary>
    internal static unsafe int SetLingerZero(int socketFd)
    {
        int* linger = stackalloc int[2] { 1, 0 }; // struct linger: l_onoff, l_linger
        return setsockopt(socketFd, IoUringConstants.SOL_SOCKET, IoUringConstants.SO_LINGER, (nint)linger, 8);
    }

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int fcntl(int fd, int cmd, int arg);

    /// <summary>Creates an event file descriptor (Linux eventfd2 syscall 290).</summary>
    [LibraryImport("libc", SetLastError = true)]
    internal static partial int eventfd(uint initval, int flags);

    /// <summary>Writes 8 bytes to an eventfd to increment its counter (wakes any waiting reader).</summary>
    [LibraryImport("libc", SetLastError = true)]
    internal static unsafe partial nint write(int fd, void* buf, nuint count);

    /// <summary>Reads 8 bytes from an eventfd, resetting its counter to zero.</summary>
    [LibraryImport("libc", SetLastError = true)]
    internal static unsafe partial nint read(int fd, void* buf, nuint count);
}
