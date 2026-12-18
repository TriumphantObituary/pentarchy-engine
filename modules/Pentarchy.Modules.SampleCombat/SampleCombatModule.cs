using Pentarchy.Engine.Abstractions;

namespace Pentarchy.Modules.SampleCombat;

/// <summary>
/// Sample Level 5 module referencing only Pentarchy.Engine.Abstractions.
/// </summary>
public sealed class SampleCombatModule : IPentarchyModule
{
    public static readonly VerbId StrikeVerb = new(100);

    public ModuleManifest Manifest => new(
        ModuleId: "Mod.SampleCombat",
        Version: "1.0.0",
        MaxEntities: 64,
        MaxSlots: 256);

    public void Register(IModuleRegistrar registrar)
    {
        registrar.RegisterSemanticInterpreter(StrikeVerb, static (ref IntentPacket packet, IWorldReadView _) =>
        {
            packet.TraitMask |= 0x01;
        });

        registrar.RegisterAccumulator(StrikeVerb, static (ref IntentPacket packet, IWorldReadView _) =>
        {
            packet.FlatAccumulator += 5.0;
        });

        registrar.RegisterTopologicalTransformer(StrikeVerb, static (in IntentPacket packet, IWorldWriteContext world) =>
        {
            if (world.TryGetAttribute(packet.TargetEntityId, "HP", out double hp))
            {
                world.SetAttribute(packet.TargetEntityId, "HP", hp - packet.SettledValue);
            }
        });
    }
}
