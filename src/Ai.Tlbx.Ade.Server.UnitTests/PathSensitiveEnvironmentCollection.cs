using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PathSensitiveEnvironmentCollection
{
    public const string Name = "PathSensitiveEnvironment";
}
