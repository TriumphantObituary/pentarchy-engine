using System;
using System.IO;
using System.Runtime.CompilerServices;
using Xunit;
using Pentarchy.Engine.Abstractions;
using Pentarchy.Engine.Kernel.Runtime;
using Pentarchy.Engine.Kernel.Sandbox;

namespace Pentarchy.Engine.Kernel.Tests.Sandbox;

public class ModuleHostTests
{
    private static string ResolveSampleModulePath()
    {
        // Locate modules/Pentarchy.Modules.SampleCombat/bin/.../Pentarchy.Modules.SampleCombat.dll
        string baseDir = AppContext.BaseDirectory;
        string repoRoot = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", ".."));
        string dllPath = Path.Combine(
            repoRoot,
            "modules",
            "Pentarchy.Modules.SampleCombat",
            "bin",
            "Debug",
            "net10.0",
            "Pentarchy.Modules.SampleCombat.dll");

        return dllPath;
    }

    [Fact]
    public void LoadExecuteAndUnload_Should_NotPinCollectibleAssemblyLoadContext()
    {
        string modulePath = ResolveSampleModulePath();
        Assert.True(File.Exists(modulePath), $"Expected sample module at {modulePath}");

        using var kernel = new SimulationKernel(pageCount: 8, blobBlocksPerTier: 8);
        ulong target = kernel.WorldContext.SpawnEntity();
        kernel.WorldContext.SetAttribute(target, "HP", 100.0);
        kernel.IntentJournal.Commit();

        WeakReference? alcRef = ExecuteAndUnloadModule(kernel, modulePath, target);

        Assert.NotNull(alcRef);
        for (int i = 0; i < 10 && alcRef!.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.False(alcRef!.IsAlive, "AssemblyLoadContext was pinned and failed to unload!");

        // Level 3 world state remains intact after Level 5 module unload
        Assert.True(kernel.WorldContext.TryGetAttribute(target, "HP", out double remainingHp));
        Assert.Equal(85.0, remainingHp); // 100 - (10 base + 5 flat)
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference? ExecuteAndUnloadModule(SimulationKernel kernel, string modulePath, ulong target)
    {
        using var host = new ModuleHost(kernel);
        var manifests = host.LoadModuleAssembly(modulePath);

        Assert.Single(manifests);
        Assert.Equal("Mod.SampleCombat", manifests[0].ModuleId);
        Assert.Equal(1, host.LoadedModuleCount);

        var strike = IntentPacket.Create(new VerbId(100), sourceEntityId: 1, targetEntityId: target, baseValue: 10.0);
        FrameExecutionReport report = kernel.StepFrame(new[] { strike });

        Assert.Equal(0, report.IntentFaults);
        Assert.True(kernel.WorldContext.TryGetAttribute(target, "HP", out double hp));
        Assert.Equal(85.0, hp);

        WeakReference? weakRef = host.UnloadModule("Mod.SampleCombat");
        Assert.Equal(0, host.LoadedModuleCount);
        return weakRef;
    }

    [Fact]
    public void ReloadModule_Should_PreserveWorldStateAcrossHotReload()
    {
        string modulePath = ResolveSampleModulePath();
        using var kernel = new SimulationKernel(pageCount: 8, blobBlocksPerTier: 8);
        using var host = new ModuleHost(kernel);

        ulong target = kernel.WorldContext.SpawnEntity();
        kernel.WorldContext.SetAttribute(target, "HP", 100.0);
        kernel.IntentJournal.Commit();

        _ = host.LoadModuleAssembly(modulePath);
        var strike = IntentPacket.Create(new VerbId(100), 1, target, baseValue: 10.0);
        kernel.StepFrame(new[] { strike }); // HP -> 85

        WeakReference? oldAlc = host.ReloadModule("Mod.SampleCombat", modulePath, out var newManifests);
        Assert.NotNull(oldAlc);
        Assert.Single(newManifests);

        // Existing HP=85 is preserved, and reloaded module applies another -15 -> HP=70
        kernel.StepFrame(new[] { strike });
        Assert.True(kernel.WorldContext.TryGetAttribute(target, "HP", out double hp));
        Assert.Equal(70.0, hp);
    }

    [Fact]
    public void QuotaExceeded_Should_RollbackWriteAndQuarantineModule()
    {
        using var kernel = new SimulationKernel(pageCount: 8, blobBlocksPerTier: 8, maxFaultsBeforeQuarantine: 1);
        ulong target = kernel.WorldContext.SpawnEntity();
        kernel.WorldContext.SetAttribute(target, "HP", 100.0);
        kernel.IntentJournal.Commit();

        var greedyVerb = new VerbId(777);
        var manifest = new ModuleManifest("Mod.Greedy", "1.0.0", MaxEntities: 1, MaxSlots: 1);
        kernel.Quotas.RegisterModule(manifest);

        IModuleRegistrar reg = kernel.Intents.CreateRegistrar("Mod.Greedy");
        reg.RegisterTopologicalTransformer(greedyVerb, (in IntentPacket p, IWorldWriteContext w) =>
        {
            w.SetAttribute(p.TargetEntityId, "HP", 1.0); // Uses slot 1 of 1
            w.SetAttribute(p.TargetEntityId, "HP", 2.0); // Exceeds MaxSlots=1 -> throws!
        });

        var packet = IntentPacket.Create(greedyVerb, 1, target);
        FrameExecutionReport report = kernel.StepFrame(new[] { packet });

        Assert.Equal(1, report.IntentFaults);
        Assert.True(kernel.FaultPolicy.IsQuarantined("Mod.Greedy"));
        Assert.True(kernel.WorldContext.TryGetAttribute(target, "HP", out double hp));
        Assert.Equal(100.0, hp); // Rolled back cleanly
    }
}
