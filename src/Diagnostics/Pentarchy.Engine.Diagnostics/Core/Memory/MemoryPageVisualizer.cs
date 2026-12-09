using System;
using System.Text;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Core.Primitives;

namespace Pentarchy.Engine.Diagnostics.Memory;

public static class MemoryPageVisualizer
{
    public static string RenderPageDump(MemoryPage page, int offsetStart = 0, int bytesToScan = 128)
    {
        ArgumentNullException.ThrowIfNull(page);

        if (bytesToScan < 0)
        {
            bytesToScan = 0;
        }

        if (offsetStart < 0 || offsetStart >= MemoryPage.PageSize)
        {
            offsetStart = 0;
        }

        if (offsetStart + bytesToScan > MemoryPage.PageSize)
        {
            bytesToScan = MemoryPage.PageSize - offsetStart;
        }

        int alignedStart = (offsetStart / 16) * 16;
        int alignedEnd = Math.Min(MemoryPage.PageSize, offsetStart + bytesToScan);
        alignedEnd = ((alignedEnd + 15) / 16) * 16;

        ReadOnlySpan<byte> pageBuffer = page.ReadOnlyBufferSpan;
        StringBuilder sb = new();

        sb.AppendLine("  ┌───────────────────────────────────────────────────────────────────────────────────────┐");
        sb.AppendLine($"  │ HEX DUMP ── PAGE ID: {page.PageId:D3} │ PGEN: {page.PageGeneration,-5} │ OWNER: {page.EntityId,-13} │ MODE: {page.PageTypeMode} │");
        sb.AppendLine("  ├───────────────────────────────────────────────────────────────────────────────────────┤");
        sb.AppendLine("  │ OFFSET    00 10 20 30 40 50 60 70  80 90 A0 B0 C0 D0 E0 F0  ASCII                     │");
        sb.AppendLine("  ├───────────────────────────────────────────────────────────────────────────────────────┤");

        for (int row = alignedStart; row < alignedEnd; row += 16)
        {
            sb.Append($"  │ {row:X8}  ");
            int rowRemainder = Math.Min(16, alignedEnd - row);

            for (int i = 0; i < 16; i++)
            {
                if (i == 8) sb.Append(" ");
                sb.Append(i < rowRemainder ? $"{pageBuffer[row + i]:X2} " : "   ");
            }
            sb.Append(" ");

            for (int i = 0; i < rowRemainder; i++)
            {
                byte b = pageBuffer[row + i];
                sb.Append(b is >= 32 and <= 126 ? (char)b : '.');
            }

            int missingBytes = 16 - rowRemainder;
            if (missingBytes > 0)
            {
                sb.Append(new string(' ', missingBytes));
            }

            sb.AppendLine("          │");
        }

        sb.AppendLine("  └───────────────────────────────────────────────────────────────────────────────────────┘");
        return sb.ToString();
    }

    public static string RenderPageAllocationGrid(WorldStateRegistry registry, uint pageId)
    {
        ArgumentNullException.ThrowIfNull(registry);

        MemoryPage page = registry.GetPage(pageId);
        ulong owner = page.EntityId;
        ushort pageGen = page.PageGeneration;
        uint mask = page.AllocationMask;

        StringBuilder sb = new();
        sb.AppendLine($"  ┌─── PAGE ALLOCATION TRACKER [PAGE ID: {pageId:D2}] ── PGEN: {pageGen} ── OWNER: {owner} ── MASK: 0x{mask:X8}");

        for (int slot = 0; slot < MemoryPage.MaxSlots; slot++)
        {
            byte slotGen = page.GetSlotGeneration(slot);
            string slotStatus = FormatSlotDataNonMutating(registry, page, pageId, slot);
            string prefix = (slot == MemoryPage.MaxSlots - 1) ? "  └── " : "  ├── ";
            sb.AppendLine($"{prefix}Slot {slot:D2} [Gen:{slotGen:D3}]: {slotStatus}");
        }

        return sb.ToString();
    }

    private static string FormatSlotDataNonMutating(WorldStateRegistry registry, MemoryPage page, uint pageId, int slot)
    {
        if (!page.IsSlotActive(slot))
        {
            return "[VACANT]";
        }

        return page.PageTypeMode switch
        {
            0 when registry.TryFetchAttribute(pageId, slot, out AttributeTuple attr)
                => $"[ATTR] '{attr.Key}' -> {attr.Value}",
            1 when registry.TryFetchTag(pageId, slot, out MetadataTag tag)
                => $"[TAG ] \"{tag.Value}\"",
            2 when registry.TryFetchEdge(pageId, slot, out GraphEdge edge)
                => $"[EDGE] Node({edge.SourceNodeId}) -({edge.TraversalCost})-> Node({edge.DestinationNodeId}) [Flags:0x{edge.Flags:X}]",
            _ => $"[RAW ] Mode {page.PageTypeMode} active slot (unrecognized or mismatch)"
        };
    }
}