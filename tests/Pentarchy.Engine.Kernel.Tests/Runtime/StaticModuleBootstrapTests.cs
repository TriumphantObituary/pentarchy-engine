using Xunit;
using Pentarchy.Engine.Abstractions;
using Pentarchy.Engine.Kernel.Runtime;

namespace Pentarchy.Engine.Kernel.Tests.Runtime;

public class StaticModuleBootstrapTests
{
    private sealed class StaticCombatModule : IPentarchyModule
    {
        public ModuleManifest Manifest => new("Mod.StaticCombat", "1.0.0");

        public void Register(IModuleRegistrar registrar)
        {
            registrar.RegisterTopologicalTransformer(new VerbId(100), (in IntentPacket p, IWorldWriteContext w) =>
            {
                if (w.TryGetAttribute(p.TargetEntityId, "HP", out double hp))
                {
                    w.SetAttribute(p.TargetEntityId, "HP", hp - p.SettledValue);
                }
            });
        }
    }

    [Fact]
    public void RegisterModulesAndDataPacks_Should_WireStaticModulesWithoutDynamicLoading()
    {
        const string packJson = """
        {
          "moduleId": "Pack.StaticBuff",
          "version": "1.0.0",
          "rules": [
            { "verbId": 100, "flatModifier": 3.0, "scalarMultiplier": 2.0 }
          ]
        }
        """;

        using var kernel = new SimulationKernel(pageCount: 8, blobBlocksPerTier: 8);
        ulong target = kernel.WorldContext.SpawnEntity();
        kernel.WorldContext.SetAttribute(target, "HP", 100.0);
        kernel.IntentJournal.Commit();

        Assert.Equal(1, StaticModuleBootstrap.RegisterModules(kernel, new StaticCombatModule()));
        Assert.Equal(1, StaticModuleBootstrap.RegisterDataPacks(kernel, packJson));

        var strike = IntentPacket.Create(new VerbId(100), 1, target, baseValue: 7.0); // (7 + 3) * 2 = 20
        FrameExecutionReport report = kernel.StepFrame(new[] { strike });

        Assert.Equal(0, report.IntentFaults);
        Assert.True(kernel.WorldContext.TryGetAttribute(target, "HP", out double hp));
        Assert.Equal(80.0, hp);
    }
}
