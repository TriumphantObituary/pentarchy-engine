using System;
using System.Text;
using Pentarchy.Engine.Core.Memory;

namespace Pentarchy.Engine.Diagnostics.Memory;

public static class PageMutationJournalVisualizer
{
    public static string RenderJournalStatus(PageMutationJournal journal, string label)
    {
        ArgumentNullException.ThrowIfNull(journal);

        StringBuilder sb = new();
        sb.AppendLine($"  [PAGE MUTATION JOURNAL: {label}]");
        sb.AppendLine($"    ├─ Alignment : {(journal.IsCacheLineAligned ? "ALIGNED 64B" : "UNALIGNED")}");
        sb.AppendLine($"    ├─ Entries   : {journal.Count}/{journal.Capacity} ({PageMutationJournal.EntrySize}B/entry)");
        sb.AppendLine($"    └─ Status    : {(journal.IsEmpty ? "CLEAN (No uncommitted undo records)" : "ACTIVE TRANSACTION")}");
        return sb.ToString();
    }
}
