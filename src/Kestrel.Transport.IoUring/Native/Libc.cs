using System.Buffers.Binary;
using System.Net;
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
    private static unsafe partial int getpeername(int sockfd, byte* addr, uint* addrlen);

    [LibraryImport("libc")]
    private static unsafe partial int getsockname(int sockfd, byte* addr, uint* addrlen);

    /// <summary>The address of a TCP socket's peer, or null and the last error, for example if it is not connected any more.</summary>
    internal static unsafe IPEndPoint? GetPeerEndPoint(int socketFd)
    {
        byte* address = stackalloc byte[MaxAddressSize];
        uint size = MaxAddressSize;
        return getpeername(socketFd, address, &size) == 0 ? ToEndPoint(address) : null;
    }

    /// <summary>A TCP socket's own address.</summary>
    internal static unsafe IPEndPoint? GetLocalEndPoint(int socketFd)
    {
        byte* address = stackalloc byte[MaxAddressSize];
        uint size = MaxAddressSize;
        return getsockname(socketFd, address, &size) == 0 ? ToEndPoint(address) : null;
    }

    private const int MaxAddressSize = 28; // sizeof(struct sockaddr_in6)

    // struct sockaddr_in: family, port (big endian), address at 4; sockaddr_in6: flow info at 4, address at 8, scope at 24.
    private static unsafe IPEndPoint? ToEndPoint(byte* address)
    {
        const ushort AF_INET = 2, AF_INET6 = 10;
        int port = BinaryPrimitives.ReadUInt16BigEndian(new ReadOnlySpan<byte>(address + 2, 2));
        return *(ushort*)address switch
        {
            AF_INET => new IPEndPoint(new IPAddress(new ReadOnlySpan<byte>(address + 4, 4)), port),
            AF_INET6 => new IPEndPoint(new IPAddress(new ReadOnlySpan<byte>(address + 8, 16), *(uint*)(address + 24)), port),
            _ => null,
        };
    }

    [LibraryImport("libc")]
    private static partial int sched_getscheduler(int pid);

    [LibraryImport("libc")]
    private static unsafe partial int sched_setscheduler(int pid, int policy, int* priority);

    [LibraryImport("libc")]
    private static partial nint pthread_self();

    [LibraryImport("libc")]
    private static unsafe partial int pthread_getschedparam(nint thread, int* policy, int* priority);

    [LibraryImport("libc")]
    private static unsafe partial int pthread_setschedparam(nint thread, int policy, int* priority);

    /// <summary>
    /// From now on the calling thread does not interrupt the thread that wakes it; it waits for that one to pause or to use up its
    /// time slice. With an idle processor nothing changes. Leaves threads alone that have a special scheduling policy.
    /// With glibc, threads this one creates, such as workers of the ThreadPool, do not inherit it; with musl they do.
    /// </summary>
    internal static unsafe bool TryStopPreemptingOnWakeUp()
    {
        const int SCHED_OTHER = 0, SCHED_BATCH = 3;
        int priority = 0; // struct sched_param is one int
        int policy = sched_getscheduler(0);
        if (policy >= 0)
            return policy == SCHED_OTHER && sched_setscheduler(0, SCHED_BATCH, &priority) == 0;

        // musl implements only the pthread functions. With glibc the others are better: the runtime sets the policy of a new thread to
        // the one glibc remembers for its creator, and glibc remembers only what the pthread functions set.
        nint self = pthread_self();
        if (pthread_getschedparam(self, &policy, &priority) != 0 || policy != SCHED_OTHER)
            return false;
        priority = 0;
        return pthread_setschedparam(self, SCHED_BATCH, &priority) == 0;
    }

    [LibraryImport("libc", SetLastError = true)]
    internal static partial int fcntl(int fd, int cmd, int arg);

    /// <summary>Creates an event file descriptor (Linux eventfd2 syscall 290).</summary>
    [LibraryImport("libc", SetLastError = true)]
    internal static partial int eventfd(uint initval, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial nint send(int sockfd, void* buf, nuint length, int flags);

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial nint sendmsg(int sockfd, void* msghdr, int flags);

    /// <summary>
    /// Sends what the socket takes without waiting: <paramref name="length"/> bytes at <paramref name="data"/>, or what the
    /// <c>struct msghdr</c> there describes if it is negative. Returns their number or the negated error, like a completion.
    /// </summary>
    internal static unsafe int SendWithoutWaiting(int socketFd, void* data, int length)
    {
        const int Flags = (int)(IoUringConstants.MSG_DONTWAIT | IoUringConstants.MSG_NOSIGNAL);
        nint sent = length < 0 ? sendmsg(socketFd, data, Flags) : send(socketFd, data, (nuint)length, Flags);
        return sent >= 0 ? (int)sent : -Marshal.GetLastPInvokeError();
    }

    /// <summary>Writes 8 bytes to an eventfd to increment its counter (wakes any waiting reader).</summary>
    [LibraryImport("libc", SetLastError = true)]
    internal static unsafe partial nint write(int fd, void* buf, nuint count);

    /// <summary>Reads 8 bytes from an eventfd, resetting its counter to zero.</summary>
    [LibraryImport("libc", SetLastError = true)]
    internal static unsafe partial nint read(int fd, void* buf, nuint count);
}
