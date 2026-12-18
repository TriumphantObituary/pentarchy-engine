using System;

namespace Pentarchy.Engine.Abstractions;

[Flags]
public enum ModuleCapabilities : uint
{
    None = 0,
    ReadWorld = 1 << 0,
    SpawnEntities = 1 << 1,
    WriteState = 1 << 2,
    EmitIntents = 1 << 3,
    All = ReadWorld | SpawnEntities | WriteState | EmitIntents
}

public readonly record struct ModuleManifest(
    string ModuleId,
    string Version,
    int MaxEntities = 1024,
    int MaxSlots = 4096,
    ModuleCapabilities Capabilities = ModuleCapabilities.All,
    string[]? DependsOn = null);

public delegate void IntentReadHandler(ref IntentPacket packet, IWorldReadView world);
public delegate void IntentWriteHandler(in IntentPacket packet, IWorldWriteContext world);

public interface IModuleRegistrar
{
    void RegisterIngressFilter(VerbId verb, IntentReadHandler handler);
    void RegisterSemanticInterpreter(VerbId verb, IntentReadHandler handler);
    void RegisterAccumulator(VerbId verb, IntentReadHandler handler);
    void RegisterScalar(VerbId verb, IntentReadHandler handler);
    void RegisterTopologicalTransformer(VerbId verb, IntentWriteHandler handler);
}

/// <summary>
/// Entry contract implemented by Level 5 sandboxed modules.
/// </summary>
public interface IPentarchyModule
{
    ModuleManifest Manifest { get; }
    void Register(IModuleRegistrar registrar);
}
