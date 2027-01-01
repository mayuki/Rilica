namespace Rilica.Compiler.Profiles;

/// <summary>How often a method went from one of its blocks to another, which are named by the offsets in its CIL at which they begin.</summary>
internal readonly record struct CountedWay(int From, int To, long Count);
