using System;
using System.Threading;

namespace Pentarchy.Engine.Core.Memory;

/// <summary>
/// Coordinates a Live/Standby WorldStateRegistry pair and optional UnmanagedBlobArena
/// with frame-epoch tracking, reader-leased standby access, and epoch-deferred blob reclamation.
/// </summary>
public sealed class DoubleBufferedWorldState : IDisposable
{
    private readonly bool _ownsBlobArena;
    private int _activeStandbyReaders;
    private bool _disposed;

    public WorldStateRegistry Live { get; }
    public WorldStateRegistry Standby { get; }
    public UnmanagedBlobArena? BlobArena { get; }

    public ulong LiveEpoch { get; private set; } = 1;
    public ulong StandbyEpoch { get; private set; }
    public int ActiveStandbyReaders => Volatile.Read(ref _activeStandbyReaders);

    public DoubleBufferedWorldState(
        int pageCount,
        UnmanagedBlobArena? blobArena = null,
        bool ownsBlobArena = false)
    {
        Live = new WorldStateRegistry(pageCount);
        try
        {
            Standby = new WorldStateRegistry(pageCount);
        }
        catch
        {
            Live.Dispose();
            throw;
        }

        BlobArena = blobArena;
        _ownsBlobArena = ownsBlobArena;
    }

    /// <summary>
    /// Zero-allocation lease guarding a Slow Bus read against the Standby registry.
    /// </summary>
    public ref struct StandbyReadScope
    {
        private DoubleBufferedWorldState? _owner;

        public WorldStateRegistry Registry { get; }
        public ulong Epoch { get; }

        internal StandbyReadScope(DoubleBufferedWorldState owner)
        {
            _owner = owner;
            Registry = owner.Standby;
            Epoch = owner.StandbyEpoch;
        }

        public void Dispose()
        {
            DoubleBufferedWorldState? owner = Interlocked.Exchange(ref _owner, null);
            if (owner != null)
            {
                Interlocked.Decrement(ref owner._activeStandbyReaders);
            }
        }
    }

    /// <summary>
    /// Acquires a zero-GC read lease over the Standby registry at its current StandbyEpoch.
    /// </summary>
    public StandbyReadScope AcquireStandbyRead()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Interlocked.Increment(ref _activeStandbyReaders);
        return new StandbyReadScope(this);
    }

    /// <summary>
    /// Defers freeing a BlobHandle until Standby synchronizes past the current LiveEpoch.
    /// </summary>
    public void RetireBlob(BlobHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        BlobArena?.Retire(handle, LiveEpoch);
    }

    /// <summary>
    /// Synchronizes dirty pages from Live into Standby, advances epochs, and reclaims retired blobs.
    /// Throws if any StandbyReadScope is currently active.
    /// </summary>
    public int SyncStandby()
    {
        if (!TrySyncStandby(out int reclaimedBlobs))
        {
            throw new InvalidOperationException(
                "Cannot synchronize Standby registry while Slow Bus StandbyReadScope leases are active.");
        }

        return reclaimedBlobs;
    }

    /// <summary>
    /// Attempts to synchronize dirty pages from Live into Standby when no standby readers are active.
    /// </summary>
    public bool TrySyncStandby(out int reclaimedBlobs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Volatile.Read(ref _activeStandbyReaders) > 0)
        {
            reclaimedBlobs = 0;
            return false;
        }

        Standby.SyncDirtyPagesFrom(Live);

        ulong syncedEpoch = LiveEpoch;
        StandbyEpoch = syncedEpoch;
        LiveEpoch = syncedEpoch + 1;

        reclaimedBlobs = BlobArena != null ? BlobArena.ReclaimUpTo(syncedEpoch) : 0;
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Standby.Dispose();
        Live.Dispose();

        if (_ownsBlobArena)
        {
            BlobArena?.Dispose();
        }
    }
}
