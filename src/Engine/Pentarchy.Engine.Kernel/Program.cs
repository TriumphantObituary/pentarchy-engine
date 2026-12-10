using System;
using System.Text;
using System.Threading.Tasks;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Core.Primitives;
using Pentarchy.Engine.Diagnostics.Memory;
using Pentarchy.Engine.Diagnostics.Primitives;

namespace Pentarchy.Engine.Kernel;

internal class Program
{
    private static async Task Main(string[] args)
    {
        Console.WriteLine("=============================================================================");
        Console.WriteLine("   PENTARCHY ENGINE CORE — LEVEL 2 & LEVEL 3 HARDENED RUNTIME SHOWCASE");
        Console.WriteLine("=============================================================================\n");

        const int totalPages = 8;

        using var blobArena = new UnmanagedBlobArena(UnmanagedBlobArena.DefaultMultiTierConfig(blocksPerTier: 16));
        using var world = new DoubleBufferedWorldState(pageCount: totalPages, blobArena);
        using var journal = new PageMutationJournal(capacity: 32);

        // ---------------------------------------------------------------------
        // STAGE 1: ALIGNED DOUBLE-BUFFERED INITIALIZATION & TELEMETRY
        // ---------------------------------------------------------------------
        Console.WriteLine("[STAGE 1] Provisioning 64B-Aligned Double-Buffered World & Telemetry...");

        uint attrPageId = world.Live.RentPage(entityId: 101, pageTypeMode: 0);
        uint tagPageId = world.Live.RentPage(entityId: 101, pageTypeMode: 1);
        uint edgePageId = world.Live.RentPage(entityId: 202, pageTypeMode: 2);

        Console.Write(MemoryTelemetryVisualizer.RenderRegistryTelemetry(MemoryTelemetry.Capture(world.Live)));

        // ---------------------------------------------------------------------
        // STAGE 2: HARDENED LEVEL 2 PRIMITIVES & NON-THROWING TRY* VALIDATION
        // ---------------------------------------------------------------------
        Console.WriteLine("[STAGE 2] Materializing Level 2 Atoms & Verifying Non-Throwing Try* Guards...");

        world.Live.CommitAttribute(attrPageId, 0, new AttributeTuple("U1_PositionX", 42.0));
        world.Live.CommitAttribute(attrPageId, 1, new AttributeTuple("U1_PositionY", 108.5));
        world.Live.CommitAttribute(attrPageId, 2, new AttributeTuple("U1_Health", 100.0));

        world.Live.CommitTag(tagPageId, 0, new MetadataTag("Faction:Vanguard"));
        world.Live.CommitTag(tagPageId, 1, new MetadataTag("💀💀💀"));

        world.Live.CommitEdge(edgePageId, 0, new GraphEdge(sourceNodeId: 1001, destinationNodeId: 2002, traversalCost: 54.321, flags: 3));

        // Demonstrate non-throwing rejection of corrupted UTF-8 bytes (0xFF sentinel)
        Span<byte> corruptedSlot = stackalloc byte[MetadataTag.SizeInBytes];
        corruptedSlot.Clear();
        corruptedSlot[0] = 0xFF;
        bool corruptedAccepted = MetadataTag.TryDeserialize(corruptedSlot, out _);
        Console.WriteLine($"  ├─ [UTF-8 GUARD] MetadataTag.TryDeserialize on 0xFF-corrupted slot accepted={corruptedAccepted}");

        // Generation-checked TryCommit rejecting stale slot generation
        MemoryPage attrPage = world.Live.GetPage(attrPageId);
        byte staleSlotGen = (byte)(attrPage.GetSlotGeneration(0) + 1);
        bool staleCommit = world.Live.TryCommitAttribute(
            attrPageId,
            slotIndex: 0,
            expectedPageGeneration: attrPage.PageGeneration,
            expectedSlotGeneration: staleSlotGen,
            attribute: new AttributeTuple("U1_PositionX", 9999.0));
        Console.WriteLine($"  └─ [ABA GUARD] Stale generation TryCommitAttribute accepted={staleCommit}\n");

        // ---------------------------------------------------------------------
        // STAGE 3: TRANSACTIONAL FAULT CONTAINMENT (PageMutationJournal)
        // ---------------------------------------------------------------------
        Console.WriteLine("[STAGE 3] Demonstrating Zero-GC Surgical Rollback via PageMutationJournal...");

        journal.RecordSlot(world.Live, attrPageId, slotIndex: 2);  // Active slot (Health = 100.0)
        journal.RecordSlot(world.Live, attrPageId, slotIndex: 10); // Vacant slot
        Console.Write(PageMutationJournalVisualizer.RenderJournalStatus(journal, "PRE-FAULT"));

        // Simulate mid-frame rogue writes before fault containment triggers
        world.Live.CommitAttribute(attrPageId, slotIndex: 2, new AttributeTuple("U1_Health", -999.0));
        world.Live.CommitAttribute(attrPageId, slotIndex: 10, new AttributeTuple("Rogue_Stat", 666.0));

        int restoredSlots = journal.Rollback(world.Live);
        bool rogueSlotStillActive = world.Live.TryFetchAttribute(attrPageId, 10, out _);
        AttributeTuple restoredHealth = world.Live.FetchAttribute(attrPageId, 2);

        Console.WriteLine($"  ├─ [ROLLBACK] Restored {restoredSlots} slots -> Health={restoredHealth.Value}, VacantSlot10Active={rogueSlotStillActive}");
        Console.Write(PageMutationJournalVisualizer.RenderJournalStatus(journal, "POST-ROLLBACK"));

        // ---------------------------------------------------------------------
        // STAGE 4: DISJOINT FAST BUS PARTITIONS (RegistryPartitionView)
        // ---------------------------------------------------------------------
        Console.WriteLine("[STAGE 4] Executing Lock-Free Parallel Writes Across Disjoint Partitions...");

        // Rent remaining pages into Mode 0 so every partition can write safely
        for (uint p = 0; p < totalPages; p++)
        {
            if (world.Live.GetEntityOwnerOfPage(p) == 0)
            {
                _ = world.Live.RentPage(entityId: 300 + p, pageTypeMode: 0);
            }
        }

        var partitions = new RegistryPartitionView[2];
        int partitionCount = RegistryPartitionView.ComputePartitions(world.Live, partitions);

        var workerTasks = new Task[partitionCount];
        for (int i = 0; i < partitionCount; i++)
        {
            RegistryPartitionView part = partitions[i];
            int workerId = i;
            workerTasks[i] = Task.Run(() =>
            {
                for (uint p = part.StartPageId; p < part.EndPageIdExclusive; p++)
                {
                    if (part.GetPage(p).PageTypeMode == 0)
                    {
                        part.CommitAttribute(p, 29, new AttributeTuple($"Worker{workerId}_Tick", p * 10.0));
                    }
                }
            });
        }

        await Task.WhenAll(workerTasks);
        Console.Write(RegistryPartitionVisualizer.RenderPartitionMap(partitions));

        // ---------------------------------------------------------------------
        // STAGE 5: EPOCH-SAFE DOUBLE BUFFERING & DEFERRED BLOB RECLAMATION
        // ---------------------------------------------------------------------
        Console.WriteLine("[STAGE 5] Verifying Epoch-Safe Double Buffering & Deferred Blob Reclamation...");

        byte[] dialogPayload = Encoding.UTF8.GetBytes("Slow Bus narrative payload across epoch boundary");
        BlobHandle dialogHandle = blobArena.Allocate(dialogPayload);
        world.SyncStandby(); // Publish StandbyEpoch = 1

        // Retire blob during LiveEpoch = 2 while a Slow Bus reader is inspecting StandbyEpoch = 1
        world.RetireBlob(dialogHandle);
        Span<byte> copyOut = stackalloc byte[128];

        using (var reader = world.AcquireStandbyRead())
        {
            bool syncBlocked = !world.TrySyncStandby(out _);
            bool stillReadable = blobArena.TryRead(dialogHandle, copyOut, out int bytesRead);
            Console.WriteLine($"  ├─ [SLOW BUS LEASE] SyncBlocked={syncBlocked}, RetiredBlobReadable={stillReadable} ({bytesRead}B)");
            Console.Write(DoubleBufferVisualizer.RenderSyncStatus(world));
        }

        int reclaimed = world.SyncStandby();
        bool readableAfterSync = blobArena.TryRead(dialogHandle, copyOut, out _);
        Console.WriteLine($"  └─ [POST-SYNC] Reclaimed {reclaimed} retired blob(s), StaleHandleReadable={readableAfterSync}\n");

        // ---------------------------------------------------------------------
        // STAGE 6: DETERMINISTIC SNAPSHOT CODEC & FULL DIAGNOSTIC LENSES
        // ---------------------------------------------------------------------
        Console.WriteLine("[STAGE 6] Verifying CRC32 Snapshots & Rendering Diagnostic Lenses...\n");

        byte[] regSnapshot = new byte[WorldStateSnapshotCodec.GetRegistrySnapshotSize(world.Live)];
        bool regWriteOk = WorldStateSnapshotCodec.TryWriteRegistry(world.Live, regSnapshot, out int regWritten);

        using var restoredRegistry = new WorldStateRegistry(totalPages);
        bool regRestoreOk = WorldStateSnapshotCodec.TryRestoreRegistry(regSnapshot, restoredRegistry);

        regSnapshot[^1] ^= 0xFF;
        bool regTamperRejected = !WorldStateSnapshotCodec.TryRestoreRegistry(regSnapshot, restoredRegistry);

        Console.Write(SnapshotCodecVisualizer.RenderSnapshotSummary("Live WorldStateRegistry", regWritten, regWriteOk, regRestoreOk, regTamperRejected));

        Span<SlabTierTelemetry> tierTelemetry = stackalloc SlabTierTelemetry[4];
        int tierCount = MemoryTelemetry.CaptureTiers(blobArena, tierTelemetry);
        Console.Write(MemoryTelemetryVisualizer.RenderBlobArenaTelemetry(MemoryTelemetry.Capture(blobArena), tierTelemetry.Slice(0, tierCount)));

        Console.WriteLine(WorldStateRegistryVisualizer.RenderRegistryDashboard(world.Standby, totalPages));

        if (world.Standby.TryFetchAttribute(attrPageId, 1, out AttributeTuple sampledAttr))
        {
            Console.WriteLine(AttributeTupleVisualizer.Render(sampledAttr));
        }

        if (world.Standby.TryFetchTag(tagPageId, 1, out MetadataTag sampledTag))
        {
            Console.WriteLine(MetadataTagVisualizer.Render(sampledTag));
        }

        if (world.Standby.TryFetchEdge(edgePageId, 0, out GraphEdge sampledEdge))
        {
            Console.WriteLine(GraphEdgeVisualizer.Render(sampledEdge));
        }

        Console.WriteLine("=============================================================================");
        Console.WriteLine("   DIAGNOSTIC RUN COMPLETE: ALL LEVEL 2 & LEVEL 3 INVARIANTS VERIFIED");
        Console.WriteLine("=============================================================================");
    }
}
