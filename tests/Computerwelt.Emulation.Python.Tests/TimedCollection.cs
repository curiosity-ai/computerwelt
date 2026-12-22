using Xunit;

namespace Computerwelt.Emulation.Python.Tests;

/// <summary>
/// The tests that run programs against a clock, one at a time: beside each other, a program
/// that must finish inside its limit loses to the ones that are meant to use all of theirs.
/// </summary>
[CollectionDefinition(Name)]
public sealed class TimedCollection
{
    /// <summary>The collection's name.</summary>
    public const string Name = "Programs against a clock";
}
