using System;
using Xunit;
using Pentarchy.Engine.Abstractions;
using Pentarchy.Engine.Kernel.Runtime;
using Pentarchy.Engine.Kernel.Sandbox;

namespace Pentarchy.Engine.Kernel.Tests.Runtime;

public class SimulationReplayTests
{
    private const string CombatPackJson = """
    {
      "moduleId": "Pack.ReplayRules",
      "version": "1.0.0",
      "rules": [
        {
          "verbId": 100,
          "grantTraits": 2,
          "flatModifier": 4.0,
          "scalarMultiplier": 1.5
        }
      ]
    }
    """;

    private static void RegisterTestModules(SimulationKernel kernel)
    {
        DataPackModule pack = DataPackModule.FromJson(CombatPackJson);
        kernel.Quotas.RegisterModule(pack.Manifest);
        kernel.Intents.RegisterModule(pack);

        IModuleRegistrar reg = kernel.Intents.CreateRegistrar("Mod.DamageApplier");
        reg.RegisterTopologicalTransformer(new VerbId(100), (in IntentPacket p, IWorldWriteContext w) =>
        {
            if (w.TryGetAttribute(p.TargetEntityId, "HP", out double hp))
            {
                w.SetAttribute(p.TargetEntityId, "HP", hp - p.SettledValue);
            }
        });
    }

    [Fact]
    public void ReplayRecorder_Should_ReproduceIdenticalWorldStateFromSerializedBytes()
    {
        byte[] replayBytes;
        double originalFinalHp;
        ulong target;

        using (var liveKernel = new SimulationKernel(pageCount: 8, blobBlocksPerTier: 8))
        {
            RegisterTestModules(liveKernel);
            target = liveKernel.WorldContext.SpawnEntity();
            liveKernel.WorldContext.SetAttribute(target, "HP", 100.0);
            liveKernel.IntentJournal.Commit();

            var recorder = SimulationReplayRecorder.CaptureBaseline(liveKernel);

            var strike1 = new[] { IntentPacket.Create(new VerbId(100), 1, target, baseValue: 6.0) }; // (6+4)*1.5 = 15
            var strike2 = new[] { IntentPacket.Create(new VerbId(100), 1, target, baseValue: 2.0) }; // (2+4)*1.5 = 9

            recorder.RecordFrame(1, strike1);
            liveKernel.StepFrame(strike1);

            recorder.RecordFrame(2, strike2);
            liveKernel.StepFrame(strike2);

            Assert.True(liveKernel.WorldContext.TryGetAttribute(target, "HP", out originalFinalHp));
            Assert.Equal(76.0, originalFinalHp);

            replayBytes = recorder.ToBytes();
        }

        Assert.True(SimulationReplayRecorder.TryFromBytes(replayBytes, out SimulationReplayRecorder? loaded));
        Assert.NotNull(loaded);

        using var replayKernel = new SimulationKernel(pageCount: 8, blobBlocksPerTier: 8);
        RegisterTestModules(replayKernel);

        FrameExecutionReport finalReport = loaded!.ReplayTo(replayKernel);

        Assert.Equal(2UL, finalReport.FrameNumber);
        Assert.True(replayKernel.WorldContext.TryGetAttribute(target, "HP", out double replayedHp));
        Assert.Equal(originalFinalHp, replayedHp);
    }

    [Fact]
    public void ReplayRecorder_TryFromBytes_Should_RejectCorruptedOrTruncatedData()
    {
        Assert.False(SimulationReplayRecorder.TryFromBytes(ReadOnlySpan<byte>.Empty, out _));
        Assert.False(SimulationReplayRecorder.TryFromBytes(new byte[32], out _));
    }
}
