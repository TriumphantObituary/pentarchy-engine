using System;
using System.Collections.Concurrent;

namespace Pentarchy.Engine.Kernel.Runtime;

public readonly record struct ModuleFaultRecord(
    int FaultCount,
    bool IsQuarantined,
    string LastError);

/// <summary>
/// Tracks per-module fault counts and enforces quarantine containment
/// so repeatedly failing Level 5 modules are isolated from future frames.
/// </summary>
public sealed class ModuleFaultPolicy
{
    private readonly ConcurrentDictionary<string, ModuleFaultRecord> _records = new(StringComparer.Ordinal);
    private readonly int _maxFaultsBeforeQuarantine;

    public ModuleFaultPolicy(int maxFaultsBeforeQuarantine = 1)
    {
        if (maxFaultsBeforeQuarantine <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFaultsBeforeQuarantine), "Threshold must be at least 1.");
        }

        _maxFaultsBeforeQuarantine = maxFaultsBeforeQuarantine;
    }

    public bool IsQuarantined(string moduleId) =>
        _records.TryGetValue(moduleId, out ModuleFaultRecord rec) && rec.IsQuarantined;

    public bool TryGetRecord(string moduleId, out ModuleFaultRecord record) =>
        _records.TryGetValue(moduleId, out record);

    public ModuleFaultRecord RecordFault(string moduleId, string error)
    {
        return _records.AddOrUpdate(
            moduleId,
            _ => new ModuleFaultRecord(1, 1 >= _maxFaultsBeforeQuarantine, error),
            (_, existing) =>
            {
                int nextCount = existing.FaultCount + 1;
                return new ModuleFaultRecord(nextCount, nextCount >= _maxFaultsBeforeQuarantine, error);
            });
    }

    public void ClearModule(string moduleId) => _records.TryRemove(moduleId, out _);
}
