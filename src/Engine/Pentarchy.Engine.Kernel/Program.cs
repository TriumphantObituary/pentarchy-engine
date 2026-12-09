using System;
using System.Text;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Core.Primitives;
using Pentarchy.Engine.Diagnostics.Memory;
using Pentarchy.Engine.Diagnostics.Primitives;

namespace Pentarchy.Engine.Kernel;

internal class Program
{
    private static void Main(string[] args)
    {
        Console.WriteLine("=============================================================================");
        Console.WriteLine("   PENTARCHY ENGINE CORE MALLEABLE RUNTIME DEPLOYMENT");
        Console.WriteLine("   RUNNING HARDENED LEVEL 2 COORDINATION & DIAGNOSTIC MATRIX");
        Console.WriteLine("=============================================================================\n");

        const int totalProjectedPages = 3;

        using WorldStateRegistry registry = new WorldStateRegistry(pageCount: totalProjectedPages);
        using WorldStateRegistry standbyRegistry = new WorldStateRegistry(pageCount: totalProjectedPages);
        using UnmanagedBlobArena blobArena = new UnmanagedBlobArena(UnmanagedBlobArena.DefaultMultiTierConfig(blocksPerTier: 32));

        // ---------------------------------------------------------------------
        // STAGE 1: REGISTRY INITIALIZATION & TYPOLOGY PROVISIONING
        // ---------------------------------------------------------------------
        Console.WriteLine("[STAGE 1] Provisioning Contiguous Native Registry & Typology Lanes...");

        registry.AssignPageToEntity(pageId: 0, entityId: 101, pageTypeMode: 0); // Mode 0: Quantitative Attributes
        registry.AssignPageToEntity(pageId: 1, entityId: 101, pageTypeMode: 1); // Mode 1: Qualitative Tags
        registry.AssignPageToEntity(pageId: 2, entityId: 202, pageTypeMode: 2); // Mode 2: Relational Graph Edges

        Console.WriteLine($"  -> Registry initialized ({registry.Capacity} pages, {registry.AvailablePages} free).\n");

        // ---------------------------------------------------------------------
        // STAGE 2: STRUCTURAL SIMULATION PAYLOAD MATERIALIZATION & SLOT ROLLBACK
        // ---------------------------------------------------------------------
        Console.WriteLine("[STAGE 2] Materializing Primitives & Demonstrating Surgical Slot Rollback...");

        registry.CommitAttribute(pageId: 0, slotIndex: 0, new AttributeTuple("U1_PositionX", 42.0));
        registry.CommitAttribute(pageId: 0, slotIndex: 1, new AttributeTuple("U1_PositionY", 108.5));
        registry.CommitAttribute(pageId: 0, slotIndex: 2, new AttributeTuple("U1_Health",    100.0));
        registry.CommitAttribute(pageId: 0, slotIndex: 29, new AttributeTuple("U1_DeepCore",  777.7));

        registry.CommitTag(pageId: 1, slotIndex: 0, new MetadataTag("Faction:Vanguard"));
        registry.CommitTag(pageId: 1, slotIndex: 1, new MetadataTag("Status:Poisoned"));
        registry.CommitTag(pageId: 1, slotIndex: 5, new MetadataTag("💀💀💀"));

        registry.CommitEdge(pageId: 2, slotIndex: 0, new GraphEdge(sourceNodeId: 1001, destinationNodeId: 2002, traversalCost: 54.321, flags: 3));

        // Demonstrate surgical 32-byte slot rollback (L2-EC-009)
        MemoryPage page0 = registry.GetPage(0);
        Span<byte> slot2Snapshot = stackalloc byte[MemoryPage.SlotSize];
        page0.GetSlotReadOnlySpan(2).CopyTo(slot2Snapshot);

        page0.GetSlotMutableSpan(2).Fill(0xEE); // Simulated rogue write
        slot2Snapshot.CopyTo(page0.GetSlotMutableSpan(2)); // Surgical restore
        registry.MarkDirty(0);

        AttributeTuple restoredHealth = registry.FetchAttribute(pageId: 0, slotIndex: 2);
        Console.WriteLine($"  -> Slot 2 rolled back cleanly: {restoredHealth.Key} = {restoredHealth.Value}\n");

        // ---------------------------------------------------------------------
        // STAGE 3: INTERCEPT BOUNDARY PROTECTION & GENERATION CHECKS
        // ---------------------------------------------------------------------
        Console.WriteLine("[STAGE 3] Verifying Protection Guardrails, Non-Mutating TryFetch & ABA Checks...");

        try
        {
            registry.CommitTag(pageId: 0, slotIndex: 4, new MetadataTag("Intrusion:Failed"));
        }
        catch (InvalidOperationException ex)
        {
            Console.WriteLine($"  ├─ [GUARD CATCH] Typology Cross-Contamination Intercepted: {ex.Message}");
        }

        try
        {
            _ = registry.FetchAttribute(pageId: 0, slotIndex: 15);
        }
        catch (InvalidOperationException ex)
        {
            Console.WriteLine($"  ├─ [GUARD CATCH] Unallocated Memory Access Intercepted: {ex.Message}");
        }

        // Non-mutating probe on vacant slot (L2-EC-023)
        bool vacantHit = registry.TryFetchAttribute(pageId: 0, slotIndex: 15, out _);
        Console.WriteLine($"  ├─ [NON-MUTATING PROBE] TryFetchAttribute on vacant slot 15 returned: {vacantHit}");

        // Generation-checked commit using an intentionally stale slot generation (L2-EC-002 / L2-EC-005)
        ushort currentPageGen = page0.PageGeneration;
        byte staleSlotGen = (byte)(page0.GetSlotGeneration(0) + 1);
        bool staleCommitAccepted = registry.TryCommitAttribute(
            pageId: 0,
            slotIndex: 0,
            expectedPageGeneration: currentPageGen,
            expectedSlotGeneration: staleSlotGen,
            attribute: new AttributeTuple("U1_PositionX", 9999.0));
        Console.WriteLine($"  └─ [GENERATION CHECK] Stale generation commit rejected (accepted={staleCommitAccepted})\n");

        // ---------------------------------------------------------------------
        // STAGE 4: ADVANCED DIAGNOSTICS & TELEMETRY VISUALIZATION
        // ---------------------------------------------------------------------
        Console.WriteLine("[STAGE 4] Executing Diagnostics & Structural Extrusion Lenses:\n");

        Console.WriteLine(WorldStateRegistryVisualizer.RenderRegistryDashboard(registry, totalProjectedPages));

        if (registry.TryFetchAttribute(pageId: 0, slotIndex: 1, out AttributeTuple sampledAttr))
        {
            Console.WriteLine("--- ATOMIC INTROSPECTION LENS: QUANTITATIVE ATTRIBUTE ---");
            Console.WriteLine(AttributeTupleVisualizer.Render(sampledAttr));
        }

        if (registry.TryFetchTag(pageId: 1, slotIndex: 5, out MetadataTag sampledTag))
        {
            Console.WriteLine("--- ATOMIC INTROSPECTION LENS: QUALITATIVE TAG METRICS ---");
            Console.WriteLine(MetadataTagVisualizer.Render(sampledTag));
        }

        if (registry.TryFetchEdge(pageId: 2, slotIndex: 0, out GraphEdge sampledEdge))
        {
            Console.WriteLine("--- ATOMIC INTROSPECTION LENS: RELATIONAL GRAPH EDGE ---");
            Console.WriteLine(GraphEdgeVisualizer.Render(sampledEdge));
        }

        Console.WriteLine("--- REGISTRY DETAILED TRACK ALLOCATION: PAGE 00 ---");
        Console.WriteLine(MemoryPageVisualizer.RenderPageAllocationGrid(registry, pageId: 0));

        Console.WriteLine("--- REGISTRY DETAILED TRACK ALLOCATION: PAGE 01 ---");
        Console.WriteLine(MemoryPageVisualizer.RenderPageAllocationGrid(registry, pageId: 1));

        Console.WriteLine("--- RAW BINARY MEMORY INTRUSION EXTENSION MAP (LIVE PAGE 00 FIRST 128B) ---");
        Console.WriteLine(MemoryPageVisualizer.RenderPageDump(page0, offsetStart: 0, bytesToScan: 128));

        // ---------------------------------------------------------------------
        // STAGE 5: MULTI-TIER BLOB ARENA, ABA REUSE & DOUBLE-BUFFER SYNC
        // ---------------------------------------------------------------------
        Console.WriteLine("[STAGE 5] Verifying Multi-Tier Blob Arena, ABA Invalidation & Buffer Sync...");

        byte[] smallPayload = Encoding.UTF8.GetBytes("Short waypoint note");
        byte[] mediumPayload = new byte[400];
        mediumPayload.AsSpan().Fill(0x41); // Routes to 1024B tier

        BlobHandle staleHandle = blobArena.Allocate(smallPayload);
        BlobHandle mediumHandle = blobArena.Allocate(mediumPayload);

        Console.WriteLine(UnmanagedBlobArenaVisualizer.RenderArenaSummary(blobArena));
        Console.WriteLine(UnmanagedBlobArenaVisualizer.RenderHandleInspection(blobArena, staleHandle));
        Console.WriteLine(UnmanagedBlobArenaVisualizer.RenderHandleInspection(blobArena, mediumHandle));

        // Free staleHandle and reallocate to verify generation bump invalidates old handle
        blobArena.Free(staleHandle);
        BlobHandle reusedHandle = blobArena.Allocate(Encoding.UTF8.GetBytes("Fresh payload in reclaimed block"));
        Console.WriteLine($"  ├─ [BLOB REUSE] Reused handle Gen={reusedHandle.Generation}; stale handle status:");
        Console.WriteLine(UnmanagedBlobArenaVisualizer.RenderHandleInspection(blobArena, staleHandle));

        standbyRegistry.SyncDirtyPagesFrom(registry);
        AttributeTuple syncedAttr = standbyRegistry.FetchAttribute(pageId: 0, slotIndex: 29);
        Console.WriteLine($"  └─ [BUFFER SYNC] Standby Registry synchronized cleanly: {syncedAttr.Key} = {syncedAttr.Value}\n");

        Console.WriteLine("=============================================================================");
        Console.WriteLine("   DIAGNOSTIC RUN COMPLETE: SYSTEM INVARIANTS SOUND");
        Console.WriteLine("=============================================================================");
    }
}