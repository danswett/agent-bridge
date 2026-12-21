using Xunit;

// Tests with a wall-clock bound run alone: xunit runs this collection after the parallel ones, so contention cannot fail the bound (#8978).
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WallClockTimingCollection
{
    public const string Name = "Wall-clock timing";
}