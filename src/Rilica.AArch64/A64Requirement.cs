namespace Rilica.AArch64;

/// <summary>
/// What a processor has to have for an instruction: any of the alternatives, each of which is all the features in it.
/// </summary>
public sealed class A64Requirement
{
    /// <summary>The requirement of what every processor has.</summary>
    public static readonly A64Requirement None = new([[]]);

    private readonly A64Feature[][] _alternatives;

    internal A64Requirement(A64Feature[][] alternatives) => _alternatives = alternatives;

    public bool IsMetBy(IReadOnlySet<A64Feature> features) =>
        Array.Exists(_alternatives, alternative => Array.TrueForAll(alternative, features.Contains));

    /// <summary>The features as a message names them ("SVE or SME", "AdvSIMD and FP16"); empty where nothing is required.</summary>
    public override string ToString() =>
        string.Join(" or ", _alternatives.Select(static alternative => string.Join(" and ", alternative)));
}
