using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Kernel.Runtime;

namespace Pentarchy.Engine.Kernel.Scheduling;

public delegate void FastBusPartitionSystem(RegistryPartitionView partition, PageMutationJournal journal);

/// <summary>
/// Frame-synchronous scheduler executing deterministic systems in parallel
/// across disjoint RegistryPartitionView slices with per-worker PageMutationJournals.
/// </summary>
public sealed class FastBusScheduler : IDisposable
{
    private readonly record struct SystemEntry(string ModuleId, FastBusPartitionSystem System);

    private readonly List<SystemEntry> _systems = new();
    private readonly int _workerCount;
    private readonly RegistryPartitionView[] _partitions;
    private readonly PageMutationJournal[] _journals;
    private bool _disposed;

    public int WorkerCount => _workerCount;

    public FastBusScheduler(int workerCount = 0, int journalCapacityPerWorker = 256)
    {
        _workerCount = workerCount > 0 ? workerCount : Math.Max(1, Environment.ProcessorCount);
        _partitions = new RegistryPartitionView[_workerCount];
        _journals = new PageMutationJournal[_workerCount];

        for (int i = 0; i < _workerCount; i++)
        {
            _journals[i] = new PageMutationJournal(journalCapacityPerWorker);
        }
    }

    public void RegisterSystem(string moduleId, FastBusPartitionSystem system)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(moduleId))
        {
            throw new ArgumentException("ModuleId cannot be null or whitespace.", nameof(moduleId));
        }

        ArgumentNullException.ThrowIfNull(system);
        _systems.Add(new SystemEntry(moduleId, system));
        _systems.Sort(static (a, b) => string.CompareOrdinal(a.ModuleId, b.ModuleId));
    }

    public void UnregisterModule(string moduleId)
    {
        if (string.IsNullOrEmpty(moduleId))
        {
            return;
        }

        _systems.RemoveAll(s => string.Equals(s.ModuleId, moduleId, StringComparison.Ordinal));
    }

    public int ExecuteFrame(WorldStateRegistry liveRegistry, ModuleFaultPolicy? faultPolicy = null, Action<string>? traceLog = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(liveRegistry);

        if (_systems.Count == 0)
        {
            return 0;
        }

        int partitionCount = RegistryPartitionView.ComputePartitions(liveRegistry, _partitions);
        if (partitionCount == 0)
        {
            return 0;
        }

        int totalFaults = 0;

        for (int s = 0; s < _systems.Count; s++)
        {
            SystemEntry sys = _systems[s];
            if (faultPolicy != null && faultPolicy.IsQuarantined(sys.ModuleId))
            {
                continue;
            }

            int systemFaults = 0;
            Parallel.For(0, partitionCount, workerIdx =>
            {
                RegistryPartitionView partition = _partitions[workerIdx];
                PageMutationJournal journal = _journals[workerIdx];

                try
                {
                    sys.System(partition, journal);
                    journal.Commit();
                }
                catch (Exception ex)
                {
                    journal.Rollback(liveRegistry);
                    System.Threading.Interlocked.Increment(ref systemFaults);
                    traceLog?.Invoke($"[FastBus FAULT] Module={sys.ModuleId} Partition=[{partition.StartPageId}..{partition.EndPageIdExclusive}) Error={ex.Message}");
                }
            });

            if (systemFaults > 0)
            {
                totalFaults += systemFaults;
                faultPolicy?.RecordFault(sys.ModuleId, "FastBus partition exception");
            }
        }

        return totalFaults;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        for (int i = 0; i < _journals.Length; i++)
        {
            _journals[i].Dispose();
        }
    }
}
