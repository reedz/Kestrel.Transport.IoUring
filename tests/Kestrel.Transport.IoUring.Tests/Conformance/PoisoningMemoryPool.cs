using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Kestrel.Transport.IoUring.Tests.Conformance;

/// <summary>
/// A pipe pool that catches ownership violations: a returned block is filled with a poison value and checked before
/// it is handed out again (and by <see cref="Verify"/>), so a write by someone who no longer owns it is reported.
/// Blocks are reused in order, as soon as possible, to make a block returned too early reach another connection.
/// </summary>
internal sealed class PoisoningMemoryPool : MemoryPool<byte>
{
    internal const int BlockSize = 4096;
    private const byte Poison = 0xDD;

    private readonly ConcurrentQueue<Block> _free = new();
    private readonly ConcurrentQueue<string> _violations = new();
    private int _rented;
    private int _returned;

    public override int MaxBufferSize => BlockSize;

    public int Rented => Volatile.Read(ref _rented);

    /// <summary>Blocks currently held by someone.</summary>
    public int Outstanding => Volatile.Read(ref _rented) - Volatile.Read(ref _returned);

    public bool IsDisposed { get; private set; }

    public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minBufferSize, BlockSize);
        Interlocked.Increment(ref _rented);
        if (_free.TryDequeue(out Block? block))
        {
            Check(block);
            block.Reuse();
            return block;
        }

        return new Block(this);
    }

    /// <summary>Checks every free block and returns the violations seen so far.</summary>
    public string[] Verify()
    {
        foreach (Block block in _free)
            Check(block);
        return [.. _violations];
    }

    private void Check(Block block)
    {
        int at = block.Memory.Span.IndexOfAnyExcept(Poison);
        if (at >= 0)
            _violations.Enqueue($"a returned block was written at offset {at}");
    }

    private void Return(Block block)
    {
        block.Memory.Span.Fill(Poison);
        Interlocked.Increment(ref _returned);
        _free.Enqueue(block);
    }

    protected override void Dispose(bool disposing) => IsDisposed = true;

    private sealed class Block(PoisoningMemoryPool pool) : IMemoryOwner<byte>
    {
        private int _disposed;

        public Memory<byte> Memory { get; } = MemoryMarshal.CreateFromPinnedArray(
            GC.AllocateUninitializedArray<byte>(BlockSize, pinned: true), 0, BlockSize);

        public void Reuse() => Volatile.Write(ref _disposed, 0);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                pool._violations.Enqueue("a block was returned twice");
            else
                pool.Return(this);
        }
    }
}
