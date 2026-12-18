using System;
using System.IO;
using Xunit;
using Pentarchy.Engine.Abstractions;
using Pentarchy.Engine.Kernel.Runtime;
using Pentarchy.Engine.Kernel.Sandbox;
using Pentarchy.Engine.Kernel.Scheduling;

namespace Pentarchy.Engine.Kernel.Tests.Sandbox;

public class ModuleErgonomicsTests
{
    [Fact]
    public void CapabilityViolation_Should_ThrowUnauthorizedRollbackAndQuarantine()
    {
        using var kernel = new SimulationKernel(pageCount: 8, blobBlocksPerTier: 8, maxFaultsBeforeQuarantine: 1);
        ulong target = kernel.WorldContext.SpawnEntity();
        kernel.WorldContext.SetAttribute(target, "HP", 100.0);
        kernel.IntentJournal.Commit();

        var verb = new VerbId(300);
        // Grant WriteState only, NOT SpawnEntities
        var manifest = new ModuleManifest("Mod.NoSpawn", "1.0.0", Capabilities: ModuleCapabilities.ReadWorld | ModuleCapabilities.WriteState);
        kernel.Quotas.RegisterModule(manifest);

        IModuleRegistrar reg = kernel.Intents.CreateRegistrar("Mod.NoSpawn");
        reg.RegisterTopologicalTransformer(verb, (in IntentPacket p, IWorldWriteContext w) =>
        {
            w.SetAttribute(p.TargetEntityId, "HP", 1.0); // Allowed
            _ = w.SpawnEntity(); // Denied!
        });

        FrameExecutionReport report = kernel.StepFrame(new[] { IntentPacket.Create(verb, 1, target) });

        Assert.Equal(1, report.IntentFaults);
        Assert.True(kernel.FaultPolicy.IsQuarantined("Mod.NoSpawn"));
        Assert.True(kernel.WorldContext.TryGetAttribute(target, "HP", out double hp));
        Assert.Equal(100.0, hp); // Rolled back cleanly
    }

    [Fact]
    public void DataPackModule_FromJson_Should_ApplyVetoTraitsFlatAndScalarRules()
    {
        const string json = """
        {
          "moduleId": "Pack.FireEnchant",
          "version": "1.0.0",
          "rules": [
            {
              "verbId": 100,
              "vetoIfTargetAttrBelowKey": "HP",
              "vetoThreshold": 1.0,
              "grantTraits": 4,
              "flatModifier": 8.0,
              "scalarMultiplier": 2.0
            }
          ]
        }
        """;

        DataPackModule pack = DataPackModule.FromJson(json);
        using var kernel = new SimulationKernel(pageCount: 8, blobBlocksPerTier: 8);
        kernel.Quotas.RegisterModule(pack.Manifest);
        kernel.Intents.RegisterModule(pack);

        ulong target = kernel.WorldContext.SpawnEntity();
        kernel.WorldContext.SetAttribute(target, "HP", 50.0);
        kernel.IntentJournal.Commit();

        var strike = IntentPacket.Create(new VerbId(100), 1, target, baseValue: 2.0);
        IntentDispatchResult settled = kernel.Intents.Dispatch(in strike, kernel.WorldContext, kernel.World, kernel.IntentJournal, kernel.Quotas);

        Assert.False(settled.WasVetoed);
        Assert.Equal(4UL, settled.SettledPacket.TraitMask);
        Assert.Equal(20.0, settled.SettledPacket.SettledValue); // (2 + 8) * 2

        // When HP < 1.0, rule vetoes the intent
        kernel.WorldContext.SetAttribute(target, "HP", 0.5);
        kernel.IntentJournal.Commit();
        IntentDispatchResult vetoed = kernel.Intents.Dispatch(in strike, kernel.WorldContext, kernel.World, kernel.IntentJournal, kernel.Quotas);
        Assert.True(vetoed.WasVetoed);
    }

    [Fact]
    public void HotReloadWatcher_Should_ReloadQueuedModuleAtFrameBoundary()
    {
        string baseDir = AppContext.BaseDirectory;
        string repoRoot = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", ".."));
        string dllPath = Path.Combine(
            repoRoot, "modules", "Pentarchy.Modules.SampleCombat", "bin", "Debug", "net10.0", "Pentarchy.Modules.SampleCombat.dll");

        string watchDir = Path.Combine(Path.GetTempPath(), "pentarchy_watch_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(watchDir);

        try
        {
            using var kernel = new SimulationKernel(pageCount: 8, blobBlocksPerTier: 8);
            using var host = new ModuleHost(kernel);
            using var watcher = new ModuleHotReloadWatcher(host, watchDir, debounceMilliseconds: 0);

            _ = host.LoadModuleAssembly(dllPath);
            watcher.TrackModulePath(dllPath, "Mod.SampleCombat");

            watcher.QueueReload(dllPath);
            Assert.Equal(1, watcher.PendingCount);

            int reloaded = watcher.ProcessPendingReloads();
            Assert.Equal(1, reloaded);
            Assert.Equal(0, watcher.PendingCount);
            Assert.Equal(1, host.LoadedModuleCount);
        }
        finally
        {
            if (Directory.Exists(watchDir))
            {
                Directory.Delete(watchDir, recursive: true);
            }
        }
    }
}
