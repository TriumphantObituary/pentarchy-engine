using System;
using System.Threading.Tasks;
using Xunit;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Core.Primitives;
using Pentarchy.Engine.Kernel.Routing;
using Pentarchy.Engine.Kernel.Runtime;
using Pentarchy.Engine.Kernel.Scheduling;

namespace Pentarchy.Engine.Kernel.Tests.Scheduling;

public class DualBusSchedulerTests
{
    [Fact]
    public void DeferredCommandBuffer_Should_ApplyValidAndRejectStaleCommands()
    {
        using var registry = new WorldStateRegistry(pageCount: 2);
        uint pageId = registry.RentPage(entityId: 10, pageTypeMode: 0);
        MemoryPage page = registry.GetPage(pageId);

        var reg0 = new RoutingRegister(pageId, slotIndex: 0, pageTypeMode: 0, page.PageGeneration);
        var reg1 = new RoutingRegister(pageId, slotIndex: 1, pageTypeMode: 0, page.PageGeneration);
        byte validSlot0Gen = page.GetSlotGeneration(0);
        byte staleSlot1Gen = (byte)(page.GetSlotGeneration(1) + 1);

        using var buffer = new DeferredCommandBuffer(capacity: 8);
        Assert.True(buffer.IsCacheLineAligned);
        Assert.True(buffer.TryEnqueueAttribute(reg0, validSlot0Gen, new AttributeTuple("Speed", 12.5)));
        Assert.True(buffer.TryEnqueueAttribute(reg1, staleSlot1Gen, new AttributeTuple("Stale", 99.0)));

        buffer.DrainTo(registry, out int applied, out int rejected);

        Assert.Equal(1, applied);
        Assert.Equal(1, rejected);
        Assert.Equal(0, buffer.Count);
        Assert.Equal(12.5, registry.FetchAttribute(pageId, 0).Value);
        Assert.False(registry.TryFetchAttribute(pageId, 1, out _));
    }

    [Fact]
    public void FastBusScheduler_Should_RollbackFaultingPartitionAndQuarantineModule()
    {
        using var registry = new WorldStateRegistry(pageCount: 4);
        for (uint p = 0; p < 4; p++)
        {
            uint pid = registry.RentPage(entityId: p + 1, pageTypeMode: 0);
            registry.CommitAttribute(pid, 0, new AttributeTuple("Val", 10.0));
        }

        using var scheduler = new FastBusScheduler(workerCount: 2);
        var faultPolicy = new ModuleFaultPolicy(maxFaultsBeforeQuarantine: 1);

        scheduler.RegisterSystem("Mod.Good", (RegistryPartitionView part, PageMutationJournal journal) =>
        {
            for (uint p = part.StartPageId; p < part.EndPageIdExclusive; p++)
            {
                journal.RecordSlot(registry, p, 0);
                part.CommitAttribute(p, 0, new AttributeTuple("Val", 20.0));
            }
        });

        scheduler.RegisterSystem("Mod.Crash", (RegistryPartitionView part, PageMutationJournal journal) =>
        {
            if (part.StartPageId == 0)
            {
                journal.RecordSlot(registry, 0, 0);
                part.CommitAttribute(0, 0, new AttributeTuple("Val", -999.0));
                throw new InvalidOperationException("Boom on partition 0");
            }
        });

        int faults = scheduler.ExecuteFrame(registry, faultPolicy);

        Assert.Equal(1, faults);
        Assert.True(faultPolicy.IsQuarantined("Mod.Crash"));
        Assert.False(faultPolicy.IsQuarantined("Mod.Good"));
        Assert.Equal(20.0, registry.FetchAttribute(0, 0).Value); // Rolled back from -999.0 to 20.0
        Assert.Equal(20.0, registry.FetchAttribute(2, 0).Value);
    }

    [Fact]
    public async Task SlowBusScheduler_Should_ReadStandbyAndDrainToLive()
    {
        using var arena = new UnmanagedBlobArena(blockSize: 64, blockCount: 4);
        using var world = new DoubleBufferedWorldState(pageCount: 2, arena);
        uint pageId = world.Live.RentPage(entityId: 50, pageTypeMode: 0);
        world.Live.CommitAttribute(pageId, 0, new AttributeTuple("Energy", 10.0));
        world.SyncStandby(); // Publish StandbyEpoch = 1

        using var slowBus = new SlowBusScheduler();
        slowBus.RegisterWorker("Mod.AI", (WorldStateRegistry standby, UnmanagedBlobArena? _, DeferredCommandBuffer cmds) =>
        {
            if (standby.TryFetchAttribute(pageId, 0, out AttributeTuple current))
            {
                MemoryPage p = standby.GetPage(pageId);
                var reg = new RoutingRegister(pageId, 0, 0, p.PageGeneration);
                cmds.TryEnqueueAttribute(reg, p.GetSlotGeneration(0), new AttributeTuple("Energy", current.Value + 5.0));
            }
        });

        int faults = await slowBus.ExecuteBatchAsync(world);
        Assert.Equal(0, faults);

        slowBus.DrainAll(world.Live, out int applied, out int rejected);
        Assert.Equal(1, applied);
        Assert.Equal(0, rejected);
        Assert.Equal(15.0, world.Live.FetchAttribute(pageId, 0).Value);
    }
}
