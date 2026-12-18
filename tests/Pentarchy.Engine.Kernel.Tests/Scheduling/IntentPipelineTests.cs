using System;
using Xunit;
using Pentarchy.Engine.Abstractions;
using Pentarchy.Engine.Core.Memory;
using Pentarchy.Engine.Kernel.Routing;
using Pentarchy.Engine.Kernel.Runtime;
using Pentarchy.Engine.Kernel.Scheduling;

namespace Pentarchy.Engine.Kernel.Tests.Scheduling;

public class IntentPipelineTests
{
    private static readonly VerbId DealDamage = new(1);
    private static readonly VerbId OnDeath = new(2);

    private sealed class WeaponFlatMod : IPentarchyModule
    {
        public ModuleManifest Manifest => new("Mod.Weapon", "1.0.0");

        public void Register(IModuleRegistrar registrar)
        {
            registrar.RegisterSemanticInterpreter(DealDamage, (ref IntentPacket p, IWorldReadView _) => p.TraitMask |= 0b001);
            registrar.RegisterAccumulator(DealDamage, (ref IntentPacket p, IWorldReadView _) => p.FlatAccumulator += 5.0);
        }
    }

    private sealed class CritMultMod : IPentarchyModule
    {
        public ModuleManifest Manifest => new("Mod.Crit", "1.0.0");

        public void Register(IModuleRegistrar registrar)
        {
            registrar.RegisterSemanticInterpreter(DealDamage, (ref IntentPacket p, IWorldReadView _) => p.TraitMask |= 0b010);
            registrar.RegisterScalar(DealDamage, (ref IntentPacket p, IWorldReadView _) => p.Multiplier *= 1.5);
            registrar.RegisterTopologicalTransformer(DealDamage, (in IntentPacket p, IWorldWriteContext world) =>
            {
                if (world.TryGetAttribute(p.TargetEntityId, "HP", out double hp))
                {
                    world.SetAttribute(p.TargetEntityId, "HP", hp - p.SettledValue);
                }
            });
        }
    }

    [Fact]
    public void Pipeline_Should_ProduceIdenticalResultsRegardlessOfModuleLoadOrder()
    {
        double RunWithOrder(bool weaponFirst)
        {
            using var arena = new UnmanagedBlobArena(blockSize: 64, blockCount: 4);
            using var world = new DoubleBufferedWorldState(pageCount: 4, arena);
            using var journal = new PageMutationJournal(capacity: 16);
            var directory = new EntityStateDirectory(world.Live);
            var marshaler = new StateMarshaler(world, directory, journal);
            var context = new KernelWorldContext(world, directory, marshaler);

            ulong target = context.SpawnEntity();
            context.SetAttribute(target, "HP", 100.0);
            journal.Commit();

            var pipeline = new IntentPipeline();
            if (weaponFirst)
            {
                pipeline.RegisterModule(new WeaponFlatMod());
                pipeline.RegisterModule(new CritMultMod());
            }
            else
            {
                pipeline.RegisterModule(new CritMultMod());
                pipeline.RegisterModule(new WeaponFlatMod());
            }

            var packet = IntentPacket.Create(DealDamage, sourceEntityId: 99, targetEntityId: target, baseValue: 10.0);
            IntentDispatchResult result = pipeline.Dispatch(in packet, context, world, journal);

            Assert.False(result.Faulted);
            Assert.False(result.WasVetoed);
            Assert.Equal(0b011UL, result.SettledPacket.TraitMask);
            Assert.Equal(22.5, result.SettledPacket.SettledValue); // (10 + 5) * 1.5
            Assert.True(context.TryGetAttribute(target, "HP", out double remainingHp));
            return remainingHp;
        }

        double hpOrderA = RunWithOrder(weaponFirst: true);
        double hpOrderB = RunWithOrder(weaponFirst: false);

        Assert.Equal(77.5, hpOrderA);
        Assert.Equal(hpOrderA, hpOrderB);
    }

    [Fact]
    public void IngressVeto_Should_ShortCircuitDownstreamStagesAndLeaveMemoryUntouched()
    {
        using var arena = new UnmanagedBlobArena(blockSize: 64, blockCount: 4);
        using var world = new DoubleBufferedWorldState(pageCount: 4, arena);
        using var journal = new PageMutationJournal(capacity: 16);
        var directory = new EntityStateDirectory(world.Live);
        var marshaler = new StateMarshaler(world, directory, journal);
        var context = new KernelWorldContext(world, directory, marshaler);

        ulong target = context.SpawnEntity();
        context.SetAttribute(target, "HP", 100.0);
        journal.Commit();

        var pipeline = new IntentPipeline();
        bool stage2Ran = false;
        bool stage5Ran = false;

        IModuleRegistrar reg = pipeline.CreateRegistrar("Mod.Shield");
        reg.RegisterIngressFilter(DealDamage, (ref IntentPacket p, IWorldReadView _) => p.IsVetoed = true);
        reg.RegisterSemanticInterpreter(DealDamage, (ref IntentPacket _, IWorldReadView _) => stage2Ran = true);
        reg.RegisterTopologicalTransformer(DealDamage, (in IntentPacket _, IWorldWriteContext _) => stage5Ran = true);

        var packet = IntentPacket.Create(DealDamage, 1, target, baseValue: 50.0);
        IntentDispatchResult result = pipeline.Dispatch(in packet, context, world, journal);

        Assert.True(result.WasVetoed);
        Assert.False(result.Faulted);
        Assert.False(stage2Ran);
        Assert.False(stage5Ran);
        Assert.True(context.TryGetAttribute(target, "HP", out double hp));
        Assert.Equal(100.0, hp);
    }

    [Fact]
    public void Stage5Fault_Should_RollbackLevel3MemoryAndIdentifyFaultingModule()
    {
        using var arena = new UnmanagedBlobArena(blockSize: 64, blockCount: 4);
        using var world = new DoubleBufferedWorldState(pageCount: 4, arena);
        using var journal = new PageMutationJournal(capacity: 16);
        var directory = new EntityStateDirectory(world.Live);
        var marshaler = new StateMarshaler(world, directory, journal);
        var context = new KernelWorldContext(world, directory, marshaler);

        ulong target = context.SpawnEntity();
        context.SetAttribute(target, "HP", 100.0);
        journal.Commit();

        var pipeline = new IntentPipeline();
        IModuleRegistrar badReg = pipeline.CreateRegistrar("Mod.Faulty");
        badReg.RegisterTopologicalTransformer(DealDamage, (in IntentPacket p, IWorldWriteContext w) =>
        {
            w.SetAttribute(p.TargetEntityId, "HP", 0.0); // Rogue mutation before crash
            throw new InvalidOperationException("Simulated mod crash!");
        });

        var packet = IntentPacket.Create(DealDamage, 1, target, baseValue: 25.0);
        IntentDispatchResult result = pipeline.Dispatch(in packet, context, world, journal);

        Assert.True(result.Faulted);
        Assert.Equal("Mod.Faulty", result.FaultingModuleId);
        Assert.True(journal.IsEmpty);
        Assert.True(context.TryGetAttribute(target, "HP", out double hp));
        Assert.Equal(100.0, hp); // Surgically rolled back
    }

    [Fact]
    public void CascadingIntents_Should_RespectMaxCascadeDepthAndUnregister()
    {
        using var arena = new UnmanagedBlobArena(blockSize: 64, blockCount: 4);
        using var world = new DoubleBufferedWorldState(pageCount: 4, arena);
        using var journal = new PageMutationJournal(capacity: 16);
        var directory = new EntityStateDirectory(world.Live);
        var marshaler = new StateMarshaler(world, directory, journal);
        var context = new KernelWorldContext(world, directory, marshaler);

        ulong target = context.SpawnEntity();
        var pipeline = new IntentPipeline();
        IModuleRegistrar reg = pipeline.CreateRegistrar("Mod.Cascade");

        reg.RegisterTopologicalTransformer(DealDamage, (in IntentPacket p, IWorldWriteContext w) =>
        {
            var followUp = IntentPacket.Create(OnDeath, p.SourceEntityId, p.TargetEntityId, cascadeDepth: (byte)(p.CascadeDepth + 1));
            Assert.True(w.TryEmitIntent(in followUp));

            var tooDeep = IntentPacket.Create(OnDeath, p.SourceEntityId, p.TargetEntityId, cascadeDepth: KernelWorldContext.MaxCascadeDepth + 1);
            Assert.False(w.TryEmitIntent(in tooDeep));
        });

        reg.RegisterTopologicalTransformer(OnDeath, (in IntentPacket p, IWorldWriteContext w) =>
        {
            w.SetAttribute(p.TargetEntityId, "Dead", 1.0);
        });

        var packet = IntentPacket.Create(DealDamage, 1, target, baseValue: 10.0);
        IntentDispatchResult result = pipeline.Dispatch(in packet, context, world, journal);

        Assert.False(result.Faulted);
        Assert.Equal(2, result.IntentsProcessed);
        Assert.True(context.TryGetAttribute(target, "Dead", out double deadFlag));
        Assert.Equal(1.0, deadFlag);

        // Verify UnregisterModule purges handlers cleanly
        pipeline.UnregisterModule("Mod.Cascade");
        var secondPacket = IntentPacket.Create(DealDamage, 1, target, baseValue: 10.0);
        IntentDispatchResult afterUnregister = pipeline.Dispatch(in secondPacket, context, world, journal);
        Assert.Equal(1, afterUnregister.IntentsProcessed);
    }
}
