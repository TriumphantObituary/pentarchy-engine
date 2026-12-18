using System;
using System.Threading.Tasks;
using Xunit;
using Pentarchy.Engine.Abstractions;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Kernel.Runtime;
using Pentarchy.Engine.Kernel.Scheduling;

namespace Pentarchy.Engine.Kernel.Tests.Runtime;

public class WorldQueryTests
{
    [Fact]
    public void WorldContext_Should_QueryEntitiesByAttributeTagAndOutgoingEdges()
    {
        using var kernel = new SimulationKernel(pageCount: 8, blobBlocksPerTier: 8);
        ulong e1 = kernel.WorldContext.SpawnEntity();
        ulong e2 = kernel.WorldContext.SpawnEntity();
        ulong e3 = kernel.WorldContext.SpawnEntity();

        kernel.WorldContext.SetAttribute(e1, "HP", 100.0);
        kernel.WorldContext.SetAttribute(e2, "HP", 50.0);
        kernel.WorldContext.SetAttribute(e3, "Mana", 25.0);

        kernel.WorldContext.SetText(e1, "Faction:Red");
        kernel.WorldContext.SetText(e3, "Faction:Red");

        kernel.WorldContext.AddEdge(e1, e2, traversalCost: 4.5, flags: 0b101);
        kernel.WorldContext.AddEdge(e1, e3, traversalCost: 9.0, flags: 0b010);

        Span<ulong> hpEntities = stackalloc ulong[8];
        int hpCount = kernel.WorldContext.QueryEntitiesWithAttribute("HP", hpEntities);
        Assert.Equal(2, hpCount);
        Assert.Contains(e1, hpEntities.Slice(0, hpCount).ToArray());
        Assert.Contains(e2, hpEntities.Slice(0, hpCount).ToArray());

        Span<ulong> redEntities = stackalloc ulong[8];
        int redCount = kernel.WorldContext.QueryEntitiesWithTag("Faction:Red", redEntities);
        Assert.Equal(2, redCount);
        Assert.Contains(e1, redEntities.Slice(0, redCount).ToArray());
        Assert.Contains(e3, redEntities.Slice(0, redCount).ToArray());

        Span<EdgeSnapshot> edges = stackalloc EdgeSnapshot[4];
        int edgeCount = kernel.WorldContext.GetOutgoingEdges(e1, edges);
        Assert.Equal(2, edgeCount);
        Assert.Equal(e2, edges[0].DestinationNodeId);
        Assert.Equal(4.5, edges[0].TraversalCost);
        Assert.Equal(0b101u, edges[0].Flags);
    }

    [Fact]
    public async Task SlowBus_ProposedIntents_Should_ExecuteThrough5StagePipelineOnNextFrame()
    {
        using var kernel = new SimulationKernel(pageCount: 8, blobBlocksPerTier: 8);
        ulong hero = kernel.WorldContext.SpawnEntity();
        kernel.WorldContext.SetAttribute(hero, "HP", 40.0);
        kernel.IntentJournal.Commit();
        kernel.World.SyncStandby();

        var regenVerb = new VerbId(55);
        IModuleRegistrar reg = kernel.Intents.CreateRegistrar("Mod.Regen");
        reg.RegisterTopologicalTransformer(regenVerb, (in IntentPacket p, IWorldWriteContext w) =>
        {
            if (w.TryGetAttribute(p.TargetEntityId, "HP", out double hp))
            {
                w.SetAttribute(p.TargetEntityId, "HP", hp + p.SettledValue);
            }
        });

        kernel.SlowBus.RegisterWorker("Mod.SlowAI", (WorldStateRegistry _, UnmanagedBlobArena? _, DeferredCommandBuffer _) =>
        {
            kernel.SlowBus.ProposeIntent(IntentPacket.Create(regenVerb, hero, hero, baseValue: 15.0));
        });

        await kernel.SlowBus.ExecuteBatchAsync(kernel.World);
        FrameExecutionReport report = kernel.StepFrame();

        Assert.Equal(1, report.IntentsProcessed);
        Assert.True(kernel.WorldContext.TryGetAttribute(hero, "HP", out double hp));
        Assert.Equal(55.0, hp);
    }
}
