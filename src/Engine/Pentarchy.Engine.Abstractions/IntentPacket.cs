namespace Pentarchy.Engine.Abstractions;

/// <summary>
/// Zero-GC, value-type intent packet passed through the 5-stage algebraic pipeline.
/// </summary>
public struct IntentPacket
{
    public VerbId Verb { get; init; }
    public ulong SourceEntityId { get; init; }
    public ulong TargetEntityId { get; init; }

    /// <summary>
    /// Stage 1 (Ingress Filter): Set to true by any handler to veto downstream stages.
    /// </summary>
    public bool IsVetoed { get; set; }

    /// <summary>
    /// Stage 2 (Semantic Interpreter): Commutative bitmask of contextual traits.
    /// </summary>
    public ulong TraitMask { get; set; }

    /// <summary>
    /// Base numeric value before Stage 3 flat additions and Stage 4 multipliers.
    /// </summary>
    public double BaseValue { get; init; }

    /// <summary>
    /// Stage 3 (Accumulator): Sum of flat numeric modifiers.
    /// </summary>
    public double FlatAccumulator { get; set; }

    /// <summary>
    /// Stage 4 (Scalar): Product of multiplicative modifiers (defaults to 1.0).
    /// </summary>
    public double Multiplier { get; set; }

    /// <summary>
    /// Bounded cascade depth to prevent infinite intent-emission loops.
    /// </summary>
    public byte CascadeDepth { get; init; }

    public readonly double SettledValue => (BaseValue + FlatAccumulator) * Multiplier;

    public static IntentPacket Create(
        VerbId verb,
        ulong sourceEntityId,
        ulong targetEntityId,
        double baseValue = 0.0,
        byte cascadeDepth = 0) => new()
    {
        Verb = verb,
        SourceEntityId = sourceEntityId,
        TargetEntityId = targetEntityId,
        BaseValue = baseValue,
        Multiplier = 1.0,
        CascadeDepth = cascadeDepth
    };
}
