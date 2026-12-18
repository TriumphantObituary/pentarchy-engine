using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Pentarchy.Engine.Abstractions;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Kernel.Runtime;

namespace Pentarchy.Engine.Kernel.Scheduling;

public delegate void SlowBusWorkerSystem(
    WorldStateRegistry standbyRegistry,
    UnmanagedBlobArena? blobArena,
    DeferredCommandBuffer commandBuffer);

/// <summary>
/// Latency-tolerant background scheduler executing workers inside DoubleBufferedWorldState.StandbyReadScope
/// and collecting generation-checked mutations into per-worker DeferredCommandBuffers.
/// </summary>
public sealed class SlowBusScheduler : IDisposable
{
    private readonly record struct WorkerEntry(string ModuleId, SlowBusWorkerSystem Worker, DeferredCommandBuffer Buffer);

    private readonly List<WorkerEntry> _workers = new();
    private readonly Queue<IntentPacket> _proposedIntents = new(64);
    private readonly object _intentSync = new();
    private readonly int _commandBufferCapacity;
    private bool _disposed;

    public SlowBusScheduler(int commandBufferCapacity = 256)
    {
        _commandBufferCapacity = commandBufferCapacity;
    }

    public void RegisterWorker(string moduleId, SlowBusWorkerSystem worker)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(moduleId))
        {
            throw new ArgumentException("ModuleId cannot be null or whitespace.", nameof(moduleId));
        }

        ArgumentNullException.ThrowIfNull(worker);
        _workers.Add(new WorkerEntry(moduleId, worker, new DeferredCommandBuffer(_commandBufferCapacity)));
        _workers.Sort(static (a, b) => string.CompareOrdinal(a.ModuleId, b.ModuleId));
    }

    public void UnregisterModule(string moduleId)
    {
        if (string.IsNullOrEmpty(moduleId))
        {
            return;
        }

        for (int i = _workers.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_workers[i].ModuleId, moduleId, StringComparison.Ordinal))
            {
                _workers[i].Buffer.Dispose();
                _workers.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// Runs all non-quarantined Slow Bus workers concurrently under a StandbyReadScope lease.
    /// </summary>
    public async Task<int> ExecuteBatchAsync(
        DoubleBufferedWorldState world,
        ModuleFaultPolicy? faultPolicy = null,
        Action<string>? traceLog = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(world);

        if (_workers.Count == 0)
        {
            return 0;
        }

        int faults = 0;
        var tasks = new List<Task>(_workers.Count);
        for (int i = 0; i < _workers.Count; i++)
        {
            WorkerEntry entry = _workers[i];
            if (faultPolicy != null && faultPolicy.IsQuarantined(entry.ModuleId))
            {
                continue;
            }

            tasks.Add(Task.Run(() =>
            {
                using var readScope = world.AcquireStandbyRead();
                try
                {
                    entry.Worker(readScope.Registry, world.BlobArena, entry.Buffer);
                }
                catch (Exception ex)
                {
                    System.Threading.Interlocked.Increment(ref faults);
                    faultPolicy?.RecordFault(entry.ModuleId, ex.Message);
                    traceLog?.Invoke($"[SlowBus FAULT] Module={entry.ModuleId} Epoch={readScope.Epoch} Error={ex.Message}");
                }
            }));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return faults;
    }

    /// <summary>
    /// Drains all worker DeferredCommandBuffers into the Live registry in deterministic ModuleId order.
    /// </summary>
    public void DrainAll(WorldStateRegistry liveRegistry, out int totalApplied, out int totalRejected)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(liveRegistry);

        totalApplied = 0;
        totalRejected = 0;

        for (int i = 0; i < _workers.Count; i++)
        {
            _workers[i].Buffer.DrainTo(liveRegistry, out int applied, out int rejected);
            totalApplied += applied;
            totalRejected += rejected;
        }
    }

    /// <summary>
    /// Allows a Slow Bus worker to propose an IntentPacket to be validated and settled
    /// by the 5-Stage Intent Pipeline on the next Live frame.
    /// </summary>
    public void ProposeIntent(in IntentPacket packet)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_intentSync)
        {
            _proposedIntents.Enqueue(packet);
        }
    }

    public int DrainProposedIntents(List<IntentPacket> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(destination);

        lock (_intentSync)
        {
            int count = _proposedIntents.Count;
            while (_proposedIntents.Count > 0)
            {
                destination.Add(_proposedIntents.Dequeue());
            }
            return count;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        for (int i = 0; i < _workers.Count; i++)
        {
            _workers[i].Buffer.Dispose();
        }
        _workers.Clear();
    }
}
