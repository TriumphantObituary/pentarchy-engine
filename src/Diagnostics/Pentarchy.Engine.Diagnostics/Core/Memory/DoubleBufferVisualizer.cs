using System;
using System.Text;
using Pentarchy.Engine.Core.Memory;

namespace Pentarchy.Engine.Diagnostics.Memory;

public static class DoubleBufferVisualizer
{
    public static string RenderSyncStatus(DoubleBufferedWorldState world)
    {
        ArgumentNullException.ThrowIfNull(world);

        RegistryTelemetry live = MemoryTelemetry.Capture(world.Live);
        RegistryTelemetry standby = MemoryTelemetry.Capture(world.Standby);
        int pendingRetirements = world.BlobArena?.PendingRetirementCount ?? 0;

        StringBuilder sb = new();
        sb.AppendLine("  [DOUBLE-BUFFER SYNC STATUS]");
        sb.AppendLine($"    ├─ Epochs         : Live={world.LiveEpoch} | Standby={world.StandbyEpoch}");
        sb.AppendLine($"    ├─ Standby Leases : {world.ActiveStandbyReaders} active Slow Bus reader(s)");
        sb.AppendLine($"    ├─ Live State     : {live.AllocatedPages}/{live.Capacity} pages, {live.ActiveSlots} slots, {live.DirtyPages} dirty");
        sb.AppendLine($"    ├─ Standby State  : {standby.AllocatedPages}/{standby.Capacity} pages, {standby.ActiveSlots} slots, {standby.DirtyPages} dirty");
        sb.AppendLine($"    └─ Blob Quarantine: {pendingRetirements} pending retirement(s)");
        return sb.ToString();
    }
}
