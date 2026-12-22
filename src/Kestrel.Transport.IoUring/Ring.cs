using System.Diagnostics;
using System.Runtime.InteropServices;
using Kestrel.Transport.IoUring.Native;

namespace Kestrel.Transport.IoUring;

/// <summary>Managed wrapper around a Linux io_uring instance.</summary>
public sealed class Ring : IDisposable
{
    internal const int TeardownEnterEintrRetryLimit = 4;
    internal const int TeardownOverflowDrainRoundLimit = 4;

    internal readonly struct EnterInvocationResult
    {
        public EnterInvocationResult(int returnValue, int errno)
        {
            ReturnValue = returnValue;
            Errno = errno;
        }

        public int ReturnValue { get; }

        public int Errno { get; }

        public static EnterInvocationResult Success(int returnValue) => new(returnValue, 0);

        public static EnterInvocationResult Failure(int errno) => new(-1, errno);
    }

    internal readonly record struct TeardownCompletionSnapshot(
        uint AvailableCompletions,
        int MaterializationErrno,
        bool HasNodropOverflowBacklog);

    internal delegate EnterInvocationResult IoUringEnterInvoker(int fd, uint toSubmit, uint minComplete, uint flags);

    private readonly int _ringFd;
    private readonly SubmissionQueue _sq;
    private readonly CompletionQueue _cq;
    private readonly IoUringEnterInvoker? _enterInvoker;
    private readonly uint _features;

    // mmap regions owned by Ring — disposed in Dispose().
    private readonly nint _sqRingPtr;
    private readonly nuint _sqRingMapSize;
    private readonly nint _sqesPtr;
    private readonly nuint _sqesSize;
    private readonly nint _cqRingPtr;   // == _sqRingPtr when singleMmap
    private readonly nuint _cqMapSize;  // 0 when singleMmap
    private readonly bool _singleMmap;

    /// <summary>The actual setup flags accepted by the kernel after fallbacks.</summary>
    public uint SetupFlags { get; }

    /// <summary>
    /// Lock protecting SQ ring access (TryGetSqe, Flush).
    /// Callers must hold this lock while calling <see cref="TryGetSqe"/> and filling the SQE.
    /// <see cref="Submit"/> and <see cref="SubmitAndWait"/> acquire it internally for Flush.
    /// io_uring_enter is called OUTSIDE this lock — the kernel serializes concurrent Enter calls.
    /// </summary>
    internal readonly object SubmitLock = new();

    private int _disposed;

    /// <summary>Gets a value indicating whether io_uring is supported on this system.</summary>
    public static bool IsSupported { get; private set; }

    static Ring()
    {
        IsSupported = CheckSupport();
    }

    private static bool CheckSupport()
    {
        if (Environment.GetEnvironmentVariable("IOURING_FORCE_FALLBACK") == "1")
            return false;
        // The message header and offsets this library lays out by hand are those of 64-bit Linux.
        if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess)
            return false;
        if (!IoUringKernelFeatures.MeetsCoreMinimum(IoUringKernelFeatures.CurrentKernel()))
            return false;

        try
        {
            unsafe
            {
                IoUringParams p = default;
                int fd = IoUringNative.IoUringSetup(2, &p);
                if (fd >= 0)
                {
                    bool supported = IoUringKernelFeatures.RingSupportsRequiredOpcodes(fd);
                    Libc.close(fd);
                    return supported;
                }
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Initializes a new io_uring instance with the specified queue depth and optional setup flags.
    /// On EINVAL (typically older kernels lacking newer flag support), drops the optional flags
    /// in the order DEFER_TASKRUN → SINGLE_ISSUER → COOP_TASKRUN → SQPOLL → none, and retries.</summary>
    public Ring(uint entries, uint setupFlags = 0)
        : this(entries, setupFlags, enterInvoker: null)
    {
    }

    internal unsafe Ring(uint entries, uint setupFlags, IoUringEnterInvoker? enterInvoker)
    {
        _enterInvoker = enterInvoker;

        // Order matters: drop newest/most-restrictive flags first so older kernels still benefit
        // from older flags (e.g. COOP_TASKRUN on a 5.19 kernel that doesn't support DEFER_TASKRUN).
        // Each entry is a flag-mask removed from setupFlags on retry.
        ReadOnlySpan<uint> dropOrder = stackalloc uint[]
        {
            IoUringConstants.IORING_SETUP_DEFER_TASKRUN,
            IoUringConstants.IORING_SETUP_SINGLE_ISSUER,
            IoUringConstants.IORING_SETUP_COOP_TASKRUN,
            IoUringConstants.IORING_SETUP_SQPOLL,
        };

        IoUringParams p = default;
        p.Flags = setupFlags;
        int fd = IoUringNative.IoUringSetup(entries, &p);
        int dropIdx = 0;
        while (fd < 0)
        {
            int err = Marshal.GetLastPInvokeError();
            bool canDropSqPollForPermissions =
                err == IoUringConstants.EPERM &&
                (setupFlags & IoUringConstants.IORING_SETUP_SQPOLL) != 0;
            if (canDropSqPollForPermissions)
            {
                setupFlags &= ~IoUringConstants.IORING_SETUP_SQPOLL;
            }
            else if (err != IoUringConstants.EINVAL || setupFlags == 0)
            {
                throw new InvalidOperationException($"io_uring_setup failed with errno {err} (flags=0x{setupFlags:x})");
            }
            else
            {
                // Try dropping the next flag in the drop order; if none left, fall back to flags=0.
                bool dropped = false;
                while (dropIdx < dropOrder.Length)
                {
                    uint flag = dropOrder[dropIdx++];
                    if ((setupFlags & flag) != 0)
                    {
                        setupFlags &= ~flag;
                        dropped = true;
                        break;
                    }
                }
                if (!dropped)
                {
                    setupFlags = 0;
                }
            }
            p = default;
            p.Flags = setupFlags;
            fd = IoUringNative.IoUringSetup(entries, &p);
        }
        // Before 5.11 a poll thread only served registered files and refused ACCEPT: the ring would be created and then
        // never accept a connection.
        if ((setupFlags & IoUringConstants.IORING_SETUP_SQPOLL) != 0 &&
            (p.Features & IoUringConstants.IORING_FEAT_SQPOLL_NONFIXED) == 0)
        {
            Libc.close(fd);
            setupFlags &= ~IoUringConstants.IORING_SETUP_SQPOLL;
            p = default;
            p.Flags = setupFlags;
            fd = IoUringNative.IoUringSetup(entries, &p);
            if (fd < 0)
                throw new InvalidOperationException($"io_uring_setup failed with errno {Marshal.GetLastPInvokeError()} (flags=0x{setupFlags:x})");
        }
        SetupFlags = setupFlags;
        _features = p.Features;
        _ringFd = fd;

        bool singleMmap = (p.Features & IoUringConstants.IORING_FEAT_SINGLE_MMAP) != 0;
        nint sqRingPtr = nint.Zero;
        nint sqesPtr = nint.Zero;
        nint cqRingPtr = nint.Zero;
        nuint ringMapSize = 0;
        nuint sqesSize = 0;
        nuint cqMapSize = 0;
        try
        {
            _singleMmap = singleMmap;

            nuint sqRingSize = p.SqOff.Array + p.SqEntries * (nuint)sizeof(uint);
            nuint cqRingSize = p.CqOff.Cqes + p.CqEntries * (nuint)sizeof(IoUringCqe);
            sqesSize = p.SqEntries * (nuint)sizeof(IoUringSqe);

            // When SINGLE_MMAP is supported, SQ and CQ share one mmap region at IORING_OFF_SQ_RING.
            ringMapSize = singleMmap ? Math.Max(sqRingSize, cqRingSize) : sqRingSize;

            sqRingPtr = Libc.mmap(
                nint.Zero, ringMapSize,
                IoUringConstants.PROT_READ | IoUringConstants.PROT_WRITE,
                IoUringConstants.MAP_SHARED | IoUringConstants.MAP_POPULATE,
                fd, (long)IoUringConstants.IORING_OFF_SQ_RING);

            if (sqRingPtr == IoUringConstants.MAP_FAILED)
            {
                int errno = Marshal.GetLastPInvokeError();
                sqRingPtr = nint.Zero;
                throw new InvalidOperationException($"mmap SQ ring failed: {errno}");
            }

            sqesPtr = Libc.mmap(
                nint.Zero, sqesSize,
                IoUringConstants.PROT_READ | IoUringConstants.PROT_WRITE,
                IoUringConstants.MAP_SHARED | IoUringConstants.MAP_POPULATE,
                fd, (long)IoUringConstants.IORING_OFF_SQES);

            if (sqesPtr == IoUringConstants.MAP_FAILED)
            {
                int errno = Marshal.GetLastPInvokeError();
                sqesPtr = nint.Zero;
                throw new InvalidOperationException($"mmap SQEs failed: {errno}");
            }

            if (singleMmap)
            {
                cqRingPtr = sqRingPtr; // shared region
                cqMapSize = 0;
            }
            else
            {
                cqMapSize = cqRingSize;
                cqRingPtr = Libc.mmap(
                    nint.Zero, cqMapSize,
                    IoUringConstants.PROT_READ | IoUringConstants.PROT_WRITE,
                    IoUringConstants.MAP_SHARED | IoUringConstants.MAP_POPULATE,
                    fd, (long)IoUringConstants.IORING_OFF_CQ_RING);

                if (cqRingPtr == IoUringConstants.MAP_FAILED)
                {
                    int errno = Marshal.GetLastPInvokeError();
                    cqRingPtr = nint.Zero;
                    throw new InvalidOperationException($"mmap CQ ring failed: {errno}");
                }
            }

            _sqRingPtr = sqRingPtr;
            _sqRingMapSize = ringMapSize;
            _sqesPtr = sqesPtr;
            _sqesSize = sqesSize;
            _cqRingPtr = cqRingPtr;
            _cqMapSize = cqMapSize;

            _sq = new SubmissionQueue(sqRingPtr, sqesPtr, in p);
            _cq = new CompletionQueue(cqRingPtr, in p);
        }
        catch
        {
            if (!singleMmap && cqRingPtr != nint.Zero)
                Libc.munmap(cqRingPtr, cqMapSize);
            if (sqesPtr != nint.Zero)
                Libc.munmap(sqesPtr, sqesSize);
            if (sqRingPtr != nint.Zero)
                Libc.munmap(sqRingPtr, ringMapSize);
            Libc.close(fd);
            throw;
        }
    }

    // ── Registered files (IOSQE_FIXED_FILE) ──
    private int[]? _registeredFiles;
    private int _nextFileSlot;
    private bool _fileTableRegistered;
    private readonly Stack<int> _freeFileSlots = new();

    /// <summary>Whether fixed-file descriptors are available.</summary>
    internal bool HasRegisteredFiles => _fileTableRegistered;

    /// <summary>
    /// Initializes the registered file table. Call once before accepting connections.
    /// </summary>
    internal unsafe bool InitFileTable(int maxFiles)
    {
        _registeredFiles = new int[maxFiles];
        Array.Fill(_registeredFiles, -1);
        _nextFileSlot = 0;

        fixed (int* p = _registeredFiles)
        {
            int ret = IoUringNative.IoUringRegister(
                _ringFd, IoUringConstants.IORING_REGISTER_FILES, (nint)p, (uint)maxFiles);
            if (ret < 0)
            {
                _registeredFiles = null;
                return false;
            }
        }
        _fileTableRegistered = true;
        return true;
    }

    /// <summary>
    /// Registers an fd in the next available slot and returns the fixed-file index.
    /// Returns -1 if full.
    /// </summary>
    internal unsafe int RegisterFd(int fd)
    {
        if (_registeredFiles == null)
            return -1;

        int slot;
        if (_freeFileSlots.Count > 0)
            slot = _freeFileSlots.Pop();
        else if (_nextFileSlot < _registeredFiles.Length)
            slot = _nextFileSlot++;
        else
            return -1;

        _registeredFiles[slot] = fd;

        // Update the kernel's table for this single slot.
        var update = new IoUringFilesUpdate
        {
            Offset = (uint)slot,
            Fds = (ulong)(nint)(&fd),
        };
        int ret = IoUringNative.IoUringRegister(
            _ringFd, IoUringConstants.IORING_REGISTER_FILES_UPDATE, (nint)(&update), 1);
        if (ret < 0)
        {
            _registeredFiles[slot] = -1;
            _freeFileSlots.Push(slot);
            return -1;
        }
        return slot;
    }

    /// <summary>
    /// Unregisters an fd from its slot (sets to -1). On failure the kernel still holds a reference to the file, so
    /// the slot is not reused: it is remembered for <see cref="RetryFailedUnregisters"/> instead.
    /// </summary>
    internal bool UnregisterFd(int slot)
    {
        if (_registeredFiles == null || slot < 0 || slot >= _registeredFiles.Length)
            return false;
        if (_registeredFiles[slot] == -1)
            return true;

        if (TryRemoveRegisteredFile(slot))
            return true;

        if (!_failedUnregisters.Contains(slot))
            _failedUnregisters.Add(slot);
        return false;
    }

    // Fixed-file slots whose removal failed (owner thread only).
    private readonly List<int> _failedUnregisters = [];

    /// <summary>Fixed-file slots still registered because their removal failed.</summary>
    internal int FailedUnregisterCount => _failedUnregisters.Count;

    // Test seam: while it returns true, removing a registered file fails as if FILES_UPDATE had.
    internal Func<bool>? UnregisterFailureInjector { get; set; }

    /// <summary>Retries removing the slots whose unregister failed. Returns how many are still registered.</summary>
    internal int RetryFailedUnregisters()
    {
        for (int i = _failedUnregisters.Count - 1; i >= 0; i--)
        {
            if (TryRemoveRegisteredFile(_failedUnregisters[i]))
                _failedUnregisters.RemoveAt(i);
        }

        return _failedUnregisters.Count;
    }

    private unsafe bool TryRemoveRegisteredFile(int slot)
    {
        if (UnregisterFailureInjector?.Invoke() == true)
            return false;

        int emptyFd = -1;
        var update = new IoUringFilesUpdate
        {
            Offset = (uint)slot,
            Fds = (ulong)(nint)(&emptyFd),
        };
        int ret = IoUringNative.IoUringRegister(
            _ringFd, IoUringConstants.IORING_REGISTER_FILES_UPDATE, (nint)(&update), 1);
        if (ret < 0)
            return false;

        _registeredFiles![slot] = -1;
        _freeFileSlots.Push(slot);
        return true;
    }

    private int _ownerThreadId;

    /// <summary>The calling thread is the only one that prepares requests from now on. Checked in debug builds.</summary>
    internal void TakeOwnership() => _ownerThreadId = Environment.CurrentManagedThreadId;

    // Large sends take place in io_uring_enter, on the owner's thread: about 40 us for 128 KB. If there are many, the ring falls behind
    // while other processors are idle, and once behind it took up to half a second to catch up (measured at 70% load). So what exceeds
    // this many bytes in one submission is left to the kernel's worker threads. That costs more in total, hence not all of it: with
    // 1 MB, large responses were 9% faster at full load, but one run in eight still had a stall of 0.1 s.
    internal const int DefaultWorkerSendThreshold = 512 * 1024;
    private const int SmallSend = 16 * 1024; // cheaper than handing it over
    private const int MaxWorkers = 4; // of each ring
    private int _workerSendThreshold;
    private long _stagedSendBytes;

    /// <summary>Whether sends may take place on worker threads of the kernel.</summary>
    internal bool HasWorkers { get; private set; }

    internal long WorkerSendsForTests { get; private set; }

    /// <summary>
    /// Owner thread. Allows worker threads, if the kernel accepts a limit for them: without one it would create a thread for every send
    /// that waits. 0 leaves all sends to them (tests).
    /// </summary>
    internal unsafe void EnableWorkers(int sendThreshold)
    {
        // Before Linux 6.1; and nobody could help on a single processor.
        if (!RequiresGetEventsToDrain || Environment.ProcessorCount == 1 && sendThreshold != 0)
            return;

        uint* limits = stackalloc uint[2] { 1, (uint)Math.Min(Environment.ProcessorCount, MaxWorkers) }; // for files, and for everything else
        HasWorkers = IoUringNative.IoUringRegister(_ringFd, IoUringConstants.IORING_REGISTER_IOWQ_MAX_WORKERS, (nint)limits, 2) >= 0;
        _workerSendThreshold = sendThreshold;
    }

    /// <summary>
    /// Owner thread. The kernel could not start a worker, for example because the container may not have more threads, and has given up a
    /// send for that. True the first time.
    /// </summary>
    internal bool GiveUpWorkers()
    {
        bool had = HasWorkers;
        HasWorkers = false;
        return had;
    }

    /// <summary>Owner thread, for each send it prepares: whether this one should be left to a worker thread.</summary>
    internal bool LeaveSendToWorker(int bytes)
    {
        if (HasWorkers && _stagedSendBytes + bytes > _workerSendThreshold && (bytes >= SmallSend || _workerSendThreshold == 0))
        {
            WorkerSendsForTests++;
            return true;
        }

        _stagedSendBytes += bytes;
        return false;
    }

    [Conditional("DEBUG")]
    private void VerifyOwner()
    {
        if (_ownerThreadId != 0 && _ownerThreadId != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("A request was prepared on a thread that does not own the ring.");
    }

    internal unsafe bool TryGetSqe(out IoUringSqe* sqe)
    {
        VerifyOwner();
        if (_submissionsSealed || !_sq.TryGetSqe(out sqe))
        {
            sqe = null;
            return false;
        }

        _acquiredSqes++;
        return true;
    }

    // Operation ledger. Every SQE handed out is submitted eventually (Flush publishes it, and the kernel posts a
    // completion even for one it rejects), and every request ends with exactly one completion that has
    // IORING_CQE_F_MORE clear. Their difference is the number of requests the kernel may still be working on,
    // and therefore whether it may still read or write memory they reference. Closing the ring fd does not end
    // them synchronously: the kernel cancels them asynchronously after close() returns. Owner thread only.
    private long _acquiredSqes;
    private long _terminalCompletions;
    private bool _submissionsSealed;

    /// <summary>Submitted requests that have not yet posted their final completion.</summary>
    /// <remarks>A ring that was never enabled cannot have handed anything to the kernel.</remarks>
    internal long OutstandingOperations => IsDisabled ? 0 : _acquiredSqes - _terminalCompletions;

    /// <summary>
    /// Stops handing out SQEs (<see cref="TryGetSqe"/> reports a full queue from now on). Used once teardown has
    /// established that the kernel holds nothing, so that no late caller can start a new request on memory that
    /// is about to be released.
    /// </summary>
    internal void SealSubmissions() => _submissionsSealed = true;

    /// <summary>True when SQEs have been prepared but not yet submitted.</summary>
    internal bool HasStagedSqes => _sq.HasStaged;

    /// <summary>
    /// True when SQEs are staged locally or were published but not yet consumed by the kernel (a short or EAGAIN
    /// enter leaves them in the SQ ring). Either way a <see cref="Submit"/> is still owed.
    /// </summary>
    internal bool HasUnsubmittedSqes => _sq.HasStaged || _sq.PendingSubmit != 0;

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private int _enabled;

    /// <summary>
    /// True while a ring created with IORING_SETUP_R_DISABLED has not been enabled: the kernel rejects
    /// io_uring_enter (EBADFD), so SQEs can be prepared but nothing is submitted.
    /// </summary>
    internal bool IsDisabled =>
        (SetupFlags & IoUringConstants.IORING_SETUP_R_DISABLED) != 0 && Volatile.Read(ref _enabled) == 0;

    /// <summary>
    /// Enables a ring created with IORING_SETUP_R_DISABLED. With IORING_SETUP_SINGLE_ISSUER the calling thread
    /// becomes the only thread allowed to submit to the ring (and, on newer kernels, to register with it).
    /// </summary>
    internal void EnableRings()
    {
        if (!IsDisabled)
            return;

        if (IoUringNative.IoUringRegister(_ringFd, IoUringConstants.IORING_REGISTER_ENABLE_RINGS, 0, 0) < 0)
        {
            throw new InvalidOperationException(
                $"IORING_REGISTER_ENABLE_RINGS failed with errno {Marshal.GetLastPInvokeError()}");
        }

        Volatile.Write(ref _enabled, 1);
    }

    /// <summary>The io_uring file descriptor — needed for buffer ring registration.</summary>
    internal int Fd => _ringFd;

    /// <summary>True iff DEFER_TASKRUN is enabled — callers must always pass GETEVENTS to drain completions.</summary>
    internal bool RequiresGetEventsToDrain => (SetupFlags & IoUringConstants.IORING_SETUP_DEFER_TASKRUN) != 0;

    private bool SupportsNodropOverflowMaterialization => (_features & IoUringConstants.IORING_FEAT_NODROP) != 0;

    // Live SQ flag reporting hidden NODROP overflow-list completions that still
    // exist outside the visible CQ ring snapshot.
    internal bool HasNodropOverflowBacklog =>
        SupportsNodropOverflowMaterialization && _sq.HasOverflowBacklog;

    /// <summary>
    /// The kernel holds completions back until it is asked for them: with DEFER_TASKRUN all, otherwise those the full queue had no room
    /// for. A loop that is too busy to wait has to ask as well. It would miss the end of a receive, and go on cancelling it.
    /// </summary>
    internal bool NeedsGetEvents => RequiresGetEventsToDrain || HasNodropOverflowBacklog;

    internal bool UsesSqPollThread => (SetupFlags & IoUringConstants.IORING_SETUP_SQPOLL) != 0;

    /// <summary>
    /// SQPOLL: the tail store published by Flush must be visible before IORING_SQ_NEED_WAKEUP is read, or the poll
    /// thread can go to sleep without seeing the new entries and no wakeup is sent (liburing issues
    /// io_uring_smp_mb() here). A release store followed by an acquire load does not order that, so fence fully
    /// instead of relying on the SubmitLock release.
    /// </summary>
    private bool NeedsSqPollWakeup()
    {
        if (!UsesSqPollThread)
            return false;

        Interlocked.MemoryBarrier();
        return _sq.NeedsWakeup;
    }

    // Non-SQPOLL callers re-account kernel-visible pending SQEs on each enter/retry.
    // SQPOLL intentionally stays flush-gated so retries preserve the poll-thread behavior.
    private uint GetSubmitBudget(uint flushed) => UsesSqPollThread ? flushed : _sq.PendingSubmit;

    private uint GetRetryBudget() => UsesSqPollThread ? 0u : _sq.PendingSubmit;

    /// <summary>Flushes pending submission queue entries and submits them to the kernel.</summary>
    /// <returns>
    /// The number of SQEs accepted by the kernel for this enter call. On non-SQPOLL rings, this can
    /// include earlier or concurrently flushed kernel-visible SQEs that were still pending at enter time.
    /// </returns>
    public int Submit()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        uint flushed;
        lock (SubmitLock) { flushed = _sq.Flush(); }
        uint flags = NeedsGetEvents ? IoUringConstants.IORING_ENTER_GETEVENTS : 0u;
        if (NeedsSqPollWakeup())
            flags |= IoUringConstants.IORING_ENTER_SQ_WAKEUP;
        uint toSubmit = GetSubmitBudget(flushed);
        // An awake SQPOLL thread picks the entries up by itself; entering the kernel is what that mode avoids.
        if (flags == 0 && (toSubmit == 0 || UsesSqPollThread))
            return (int)toSubmit;
        return Enter(toSubmit, 0, flags);
    }

    /// <summary>Submits pending entries and waits for at least <paramref name="minComplete"/> completions.</summary>
    /// <returns>
    /// The number of SQEs accepted by the kernel for this enter call. On non-SQPOLL rings, this can
    /// include earlier or concurrently flushed kernel-visible SQEs that were still pending at enter time.
    /// </returns>
    public int SubmitAndWait(uint minComplete)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        uint flushed;
        lock (SubmitLock) { flushed = _sq.Flush(); }
        uint flags = minComplete > 0 || NeedsGetEvents
            ? IoUringConstants.IORING_ENTER_GETEVENTS
            : 0u;
        if (NeedsSqPollWakeup())
            flags |= IoUringConstants.IORING_ENTER_SQ_WAKEUP;
        uint toSubmit = GetSubmitBudget(flushed);
        if (flags == 0 && (toSubmit == 0 || UsesSqPollThread))
            return (int)toSubmit;
        return Enter(toSubmit, minComplete, flags);
    }

    /// <summary>
    /// Calls io_uring_enter. Thread-safe — the kernel serializes concurrent calls.
    /// Called OUTSIDE SubmitLock.
    /// </summary>
    private int InvokeEnter(uint toSubmit, uint minComplete, uint flags, out int errno)
    {
        if (_enterInvoker is null)
        {
            int ret = IoUringNative.IoUringEnter(_ringFd, toSubmit, minComplete, flags);
            errno = ret < 0 ? Marshal.GetLastPInvokeError() : 0;
            return ret;
        }

        EnterInvocationResult result = _enterInvoker(_ringFd, toSubmit, minComplete, flags);
        errno = result.Errno;
        return result.ReturnValue;
    }

    private int Enter(uint toSubmit, uint minComplete, uint flags)
    {
        int ret;
        while (true)
        {
            ret = InvokeEnter(toSubmit, minComplete, flags, out int err);
            if (ret >= 0)
                break;
            if (err == IoUringConstants.EINTR)
            {
                toSubmit = GetRetryBudget();
                continue;
            }
            if (err == IoUringConstants.EAGAIN)
                return 0;
            if (err == IoUringConstants.EBUSY)
                return 0;
            if (err == IoUringConstants.EEXIST)
            {
                // SINGLE_ISSUER: this thread is not the ring's issuer. That is a programming error, not a transient
                // condition; retrying would spin forever.
                throw new InvalidOperationException(
                    "io_uring_enter failed with EEXIST: the calling thread is not the ring's single issuer.");
            }
            throw new InvalidOperationException($"io_uring_enter failed with errno {err}");
        }
        if (ret >= toSubmit)
            _stagedSendBytes = 0;
        return ret;
    }

    /// <summary>
    /// The error with which the host refuses to enter this ring, or 0. For the start, when there is still a way back: later, a refusal that
    /// looks temporary is not given up on.
    /// </summary>
    internal int CheckEnter()
    {
        int errno = 0;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            if (InvokeEnter(0, 0, IoUringConstants.IORING_ENTER_GETEVENTS, out errno) >= 0)
                return 0;
            if (errno is not (IoUringConstants.EINTR or IoUringConstants.EAGAIN or IoUringConstants.EBUSY))
                break;
        }
        return errno;
    }

    /// <summary>
    /// Performs the teardown-only nonblocking GETEVENTS enter used to materialize deferred
    /// task work or NODROP overflow-list CQEs without waiting for a not-yet-complete accept.
    /// This path never submits SQEs and bounds retry-on-EINTR so disposal cannot hang.
    /// </summary>
    internal EnterInvocationResult EnterForTeardown()
    {
        const uint flags = IoUringConstants.IORING_ENTER_GETEVENTS;
        int eintrRetriesRemaining = TeardownEnterEintrRetryLimit;

        while (true)
        {
            int ret = InvokeEnter(0, 0, flags, out int err);
            if (ret >= 0)
                return EnterInvocationResult.Success(ret);

            switch (err)
            {
                case IoUringConstants.EINTR when eintrRetriesRemaining-- > 0:
                    continue;
                case IoUringConstants.EAGAIN:
                case IoUringConstants.EBUSY:
                    return EnterInvocationResult.Success(0);
                default:
                    return EnterInvocationResult.Failure(err);
            }
        }
    }

    /// <summary>
    /// Returns a snapshot of CQEs available to teardown after at most one bounded
    /// nonblocking GETEVENTS step. The initial boundary capture uses this to
    /// materialize DEFER_TASKRUN work, while later overflow-drain rounds can opt in to
    /// one hidden NODROP overflow-list materialization step per round. The returned
    /// flag reports whether hidden overflow-list work still remains separate from the
    /// visible CQ entries in this snapshot.
    /// </summary>
    internal TeardownCompletionSnapshot CaptureCompletionSnapshotForTeardown(
        bool materializeNodropOverflowBacklog = false)
    {
        int materializationErrno = 0;
        if (RequiresGetEventsToDrain || (materializeNodropOverflowBacklog && HasNodropOverflowBacklog))
            materializationErrno = EnterForTeardown().Errno;

        return new(
            AvailableCompletions,
            materializationErrno,
            HasNodropOverflowBacklog);
    }

    internal bool TryPeekCompletion(out IoUringCqe cqe) => _cq.TryPeekCompletion(out cqe);

    /// <inheritdoc cref="CompletionQueue.NextHasDataFor"/>
    internal bool NextCompletionHasDataFor(ulong userData) => _cq.NextHasDataFor(userData);

    /// <summary>Advances the completion queue head past the last peeked entry.</summary>
    public void AdvanceCompletion()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_cq.AdvanceHead())
            _terminalCompletions++;
    }

    /// <summary>Gets the number of completion queue entries ready to be consumed.</summary>
    public uint AvailableCompletions => IsDisposed ? 0 : _cq.Available;

    /// <summary>Number of completion queue entries the kernel allocated (by default twice the SQ size).</summary>
    internal uint CqEntries => _cq.RingEntries;

    /// <summary>Returns the kernel's CQ overflow counter.</summary>
    internal uint CqOverflowCount => _cq.OverflowCount;

    /// <summary>Releases all io_uring resources and unmaps shared memory regions.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (!_singleMmap && _cqMapSize > 0)
            Libc.munmap(_cqRingPtr, _cqMapSize);
        Libc.munmap(_sqesPtr, _sqesSize);
        Libc.munmap(_sqRingPtr, _sqRingMapSize);
        Libc.close(_ringFd);
    }
}
