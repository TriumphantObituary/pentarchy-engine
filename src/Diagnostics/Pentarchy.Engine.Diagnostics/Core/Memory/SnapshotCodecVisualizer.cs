using System.Text;

namespace Pentarchy.Engine.Diagnostics.Memory;

public static class SnapshotCodecVisualizer
{
    public static string RenderSnapshotSummary(
        string label,
        int byteSize,
        bool writeOk,
        bool restoreOk,
        bool tamperRejected)
    {
        StringBuilder sb = new();
        sb.AppendLine($"  [SNAPSHOT CODEC: {label}]");
        sb.AppendLine($"    ├─ Payload Size   : {byteSize} Bytes");
        sb.AppendLine($"    ├─ Write / Restore: write={writeOk}, restore={restoreOk}");
        sb.AppendLine($"    └─ CRC32 Tamper   : {(tamperRejected ? "REJECTED (Integrity verified)" : "NOT REJECTED")}");
        return sb.ToString();
    }
}
