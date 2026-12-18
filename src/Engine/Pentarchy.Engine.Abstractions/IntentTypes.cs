namespace Pentarchy.Engine.Abstractions;

/// <summary>
/// The five ordered algebraic stages of an IntentPacket's lifecycle.
/// Stages 1-4 are strictly read-only; Stage 5 is the single Level 3 write gate.
/// </summary>
public enum IntentStage : byte
{
    IngressFilter = 1,
    SemanticInterpreter = 2,
    Accumulator = 3,
    Scalar = 4,
    TopologicalTransformer = 5
}

/// <summary>
/// Compact 32-bit identifier for a gameplay or simulation verb routed through the intent pipeline.
/// </summary>
public readonly record struct VerbId(uint Value);
