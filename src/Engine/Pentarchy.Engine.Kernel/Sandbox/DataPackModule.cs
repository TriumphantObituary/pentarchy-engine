using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Pentarchy.Engine.Abstractions;

namespace Pentarchy.Engine.Kernel.Sandbox;

public sealed record DataPackRule(
    uint VerbId,
    string? VetoIfTargetAttrBelowKey = null,
    double VetoThreshold = 0.0,
    ulong GrantTraits = 0,
    double FlatModifier = 0.0,
    double ScalarMultiplier = 1.0);

public sealed record DataPackDefinition(
    string ModuleId,
    string Version,
    IReadOnlyList<DataPackRule> Rules,
    string[]? DependsOn = null);

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(DataPackDefinition))]
internal sealed partial class DataPackJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Compiles a declarative JSON rule pack into an IPentarchyModule with read-only Stages 1-4
/// handlers, allowing non-programmer content mods without C# DLL compilation.
/// </summary>
public sealed class DataPackModule : IPentarchyModule
{
    private readonly DataPackDefinition _definition;

    public ModuleManifest Manifest { get; }

    public DataPackModule(DataPackDefinition definition)
    {
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
        if (string.IsNullOrWhiteSpace(definition.ModuleId))
        {
            throw new ArgumentException("DataPack ModuleId cannot be empty.", nameof(definition));
        }

        Manifest = new ModuleManifest(
            ModuleId: definition.ModuleId,
            Version: string.IsNullOrWhiteSpace(definition.Version) ? "1.0.0" : definition.Version,
            MaxEntities: 0,
            MaxSlots: 0,
            Capabilities: ModuleCapabilities.ReadWorld,
            DependsOn: definition.DependsOn);
    }

    public static DataPackModule FromJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        DataPackDefinition? def = JsonSerializer.Deserialize(json, DataPackJsonContext.Default.DataPackDefinition);
        if (def == null)
        {
            throw new InvalidOperationException("Failed to deserialize DataPackDefinition JSON.");
        }

        return new DataPackModule(def);
    }

    public void Register(IModuleRegistrar registrar)
    {
        ArgumentNullException.ThrowIfNull(registrar);

        for (int i = 0; i < _definition.Rules.Count; i++)
        {
            DataPackRule rule = _definition.Rules[i];
            var verb = new VerbId(rule.VerbId);

            if (!string.IsNullOrEmpty(rule.VetoIfTargetAttrBelowKey))
            {
                string key = rule.VetoIfTargetAttrBelowKey;
                double threshold = rule.VetoThreshold;
                registrar.RegisterIngressFilter(verb, (ref IntentPacket packet, IWorldReadView world) =>
                {
                    if (world.TryGetAttribute(packet.TargetEntityId, key, out double val) && val < threshold)
                    {
                        packet.IsVetoed = true;
                    }
                });
            }

            if (rule.GrantTraits != 0)
            {
                ulong traits = rule.GrantTraits;
                registrar.RegisterSemanticInterpreter(verb, (ref IntentPacket packet, IWorldReadView _) =>
                {
                    packet.TraitMask |= traits;
                });
            }

            if (rule.FlatModifier != 0.0)
            {
                double flat = rule.FlatModifier;
                registrar.RegisterAccumulator(verb, (ref IntentPacket packet, IWorldReadView _) =>
                {
                    packet.FlatAccumulator += flat;
                });
            }

            if (rule.ScalarMultiplier != 1.0)
            {
                double mult = rule.ScalarMultiplier;
                registrar.RegisterScalar(verb, (ref IntentPacket packet, IWorldReadView _) =>
                {
                    packet.Multiplier *= mult;
                });
            }
        }
    }
}
