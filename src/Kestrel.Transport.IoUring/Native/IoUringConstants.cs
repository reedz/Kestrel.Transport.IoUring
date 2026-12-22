namespace Kestrel.Transport.IoUring.Native;

internal static class IoUringConstants
{
    public const byte IORING_OP_NOP = 0;
    public const byte IORING_OP_READV = 1;
    public const byte IORING_OP_WRITEV = 2;
    public const byte IORING_OP_FSYNC = 3;
    public const byte IORING_OP_READ_FIXED = 4;
    public const byte IORING_OP_WRITE_FIXED = 5;
    public const byte IORING_OP_POLL_ADD = 6;
    public const byte IORING_OP_POLL_REMOVE = 7;
    public const byte IORING_OP_SYNC_FILE_RANGE = 8;
    public const byte IORING_OP_SENDMSG = 9;
    public const byte IORING_OP_RECVMSG = 10;
    public const byte IORING_OP_TIMEOUT = 11;
    public const byte IORING_OP_TIMEOUT_REMOVE = 12;
    public const byte IORING_OP_ACCEPT = 13;
    public const byte IORING_OP_ASYNC_CANCEL = 14;
    public const byte IORING_OP_LINK_TIMEOUT = 15;
    public const byte IORING_OP_CONNECT = 16;
    public const byte IORING_OP_FALLOCATE = 17;
    public const byte IORING_OP_OPENAT = 18;
    public const byte IORING_OP_READ = 22;
    public const byte IORING_OP_WRITE = 23;
    public const byte IORING_OP_SEND = 26;
    public const byte IORING_OP_RECV = 27;

    public const uint IORING_ENTER_GETEVENTS = 1u;
    public const uint IORING_ENTER_SQ_WAKEUP = 2u;

    public const uint IORING_SETUP_SQPOLL = 2u;

    public const ulong IORING_OFF_SQ_RING = 0UL;
    public const ulong IORING_OFF_CQ_RING = 0x8000000UL;
    public const ulong IORING_OFF_SQES = 0x10000000UL;

    public const int PROT_READ = 1;
    public const int PROT_WRITE = 2;

    public const int MAP_SHARED = 1;
    public const int MAP_PRIVATE = 2;
    public const int MAP_ANONYMOUS = 0x20;
    public const int MAP_POPULATE = 0x8000;
    public const nint MAP_FAILED = -1;

    public const uint IORING_SQ_NEED_WAKEUP = 1u;
    public const uint IORING_SQ_CQ_OVERFLOW = 1u << 1;

    public const uint IORING_FEAT_SINGLE_MMAP = 1u;
    public const uint IORING_FEAT_NODROP = 1u << 1;
    public const uint IORING_FEAT_SQPOLL_NONFIXED = 1u << 7;

    /// <summary>User-data sentinel for the persistent eventfd READ SQE used to wake the IO loop on sends.</summary>
    public const ulong EVENTFD_USER_DATA = ulong.MaxValue - 1;
    public const ulong ACCEPT_USER_DATA = ulong.MaxValue - 2;

    /// <summary>User-data sentinel for the ASYNC_CANCEL SQE that stops the accept request on unbind.</summary>
    public const ulong ACCEPT_CANCEL_USER_DATA = ulong.MaxValue - 3;

    /// <summary>User-data sentinel for the ASYNC_CANCEL SQEs issued while disposal drains the ring.</summary>
    public const ulong TEARDOWN_CANCEL_USER_DATA = ulong.MaxValue - 4;

    // ASYNC_CANCEL flags (sqe->cancel_flags, Linux 5.19+). ALL cancels every match instead of the first;
    // ANY matches every request regardless of user_data. Older kernels reject them with EINVAL.
    public const uint IORING_ASYNC_CANCEL_ALL = 1u << 0;
    public const uint IORING_ASYNC_CANCEL_ANY = 1u << 2;

    // Socket option constants for setsockopt.
    public const int SOL_SOCKET = 1;
    public const int SO_REUSEADDR = 2;
    public const int SO_REUSEPORT = 15;
    public const int SO_LINGER = 13;
    public const int IPPROTO_TCP = 6;
    public const int TCP_NODELAY = 1;
    public const int SHUT_RDWR = 2;
    public const uint SOCK_NONBLOCK = 0x800;
    public const uint SOCK_CLOEXEC = 0x80000;

    // errno constants.
    public const int ENOSYS = 38;
    public const int ENOENT = 2;
    public const int EINTR = 4;
    public const int EPERM = 1;
    public const int EAGAIN = 11;
    public const int EINVAL = 22;
    public const int EEXIST = 17;
    public const int EBUSY = 16;
    public const int ENOMEM = 12;
    public const int ENFILE = 23;
    public const int EMFILE = 24;
    public const int ECONNABORTED = 103;
    public const int EALREADY = 114;
    public const int ECANCELED = 125;
    public const int EFD_NONBLOCK = 0x800;
    public const int EPIPE = 32;
    public const int ENETDOWN = 100;
    public const int ENETUNREACH = 101;
    public const int ECONNRESET = 104;
    public const int ENOBUFS = 105;
    public const int ENOTCONN = 107;
    public const int ETIMEDOUT = 110;
    public const int EHOSTUNREACH = 113;

    public const int F_DUPFD_CLOEXEC = 1030;

    /// <summary>send(2) flag: EPIPE without raising SIGPIPE.</summary>
    public const uint MSG_NOSIGNAL = 0x4000;

    // Multishot flags — set in the SQE OpFlags field for ACCEPT/RECV.
    public const uint IORING_ACCEPT_MULTISHOT = 1u << 0;
    public const uint IORING_RECV_MULTISHOT = 1u << 1;

    // SQE flags for buffer selection.
    public const byte IOSQE_BUFFER_SELECT = 1 << 5;
    public const byte IOSQE_ASYNC = 1 << 4;

    // CQE flags.
    public const uint IORING_CQE_F_BUFFER = 1u << 0; // CQE has buffer ID in upper flags
    public const uint IORING_CQE_F_MORE = 1u << 1;

    // CQE buffer ID extraction.
    public const int IORING_CQE_BUFFER_SHIFT = 16;

    // io_uring_register opcodes for buffer rings.
    public const uint IORING_REGISTER_PBUF_RING = 22;
    public const uint IORING_REGISTER_IOWQ_MAX_WORKERS = 19;
    public const uint IORING_UNREGISTER_PBUF_RING = 23;

    // io_uring_register opcodes for file and ring registration.
    public const uint IORING_REGISTER_FILES = 2;
    public const uint IORING_REGISTER_FILES_UPDATE = 6;
    public const uint IORING_REGISTER_PROBE = 8;
    public const uint IORING_REGISTER_ENABLE_RINGS = 12;

    // io_uring_setup flags.
    // R_DISABLED (5.10+): the ring starts disabled (io_uring_enter fails with EBADFD) until
    // IORING_REGISTER_ENABLE_RINGS; with SINGLE_ISSUER, the enabling thread becomes the issuer.
    public const uint IORING_SETUP_R_DISABLED = 1u << 6;
    public const uint IORING_SETUP_COOP_TASKRUN = 1u << 8;
    public const uint IORING_SETUP_SINGLE_ISSUER = 1u << 12;
    public const uint IORING_SETUP_DEFER_TASKRUN = 1u << 13;

    // SQE flags for fixed files.
    public const byte IOSQE_FIXED_FILE = 1 << 0;

}
