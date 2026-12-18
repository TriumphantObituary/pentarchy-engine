using System;
using System.Text;

namespace Pentarchy.Engine.Diagnostics.Kernel;

public static class KernelDiagnosticsVisualizer
{
    public static string RenderFrameReport(
        ulong frameNumber,
        ulong liveEpoch,
        ulong standbyEpoch,
        int slowApplied,
        int slowRejected,
        int fastFaults,
        int intentsProcessed,
        int intentsVetoed,
        int intentFaults,
        int blobsReclaimed,
        int loadedModules)
    {
        StringBuilder sb = new();
        sb.AppendLine($"  [KERNEL FRAME REPORT #{frameNumber:D4}]");
        sb.AppendLine($"    ├─ Epochs        : Live={liveEpoch} | Standby={standbyEpoch}");
        sb.AppendLine($"    ├─ Modules       : {loadedModules} active");
        sb.AppendLine($"    ├─ Slow Bus      : {slowApplied} applied, {slowRejected} stale rejected");
        sb.AppendLine($"    ├─ Fast Bus      : {fastFaults} fault(s)");
        sb.AppendLine($"    ├─ Intent Funnel : {intentsProcessed} processed, {intentsVetoed} vetoed, {intentFaults} fault(s)");
        sb.AppendLine($"    └─ Blob Reclaim  : {blobsReclaimed} retired block(s) freed");
        return sb.ToString();
    }

    public static string RenderIntentTrace(ReadOnlySpan<string> traceLines)
    {
        StringBuilder sb = new();
        sb.AppendLine($"  [DETERMINISTIC INTENT TRACE ({traceLines.Length} entries)]");

        for (int i = 0; i < traceLines.Length; i++)
        {
            string prefix = i == traceLines.Length - 1 ? "└─" : "├─";
            sb.AppendLine($"    {prefix} {traceLines[i]}");
        }

        return sb.ToString();
    }
}
