using Xunit.Abstractions;
using Xunit.Sdk;

namespace MultiLock.ConformanceTests.Infrastructure;

/// <summary>
/// Names the conformance rule that a test checks. The ID shows as the <c>Rule</c> trait, so
/// <c>dotnet test --filter Rule=LE-05</c> runs one rule against every provider.
/// </summary>
/// <param name="id">The ID of the rule, as the README of this project lists it.</param>
[TraitDiscoverer("MultiLock.ConformanceTests.Infrastructure.RuleTraitDiscoverer", "MultiLock.ConformanceTests")]
[AttributeUsage(AttributeTargets.Method)]
public sealed class RuleAttribute(string id) : Attribute, ITraitAttribute
{
    /// <summary>
    /// Gets the ID of the rule.
    /// </summary>
    public string Id { get; } = id;
}

/// <summary>
/// Turns <see cref="RuleAttribute"/> into the <c>Rule</c> trait.
/// </summary>
public sealed class RuleTraitDiscoverer : ITraitDiscoverer
{
    /// <inheritdoc />
    public IEnumerable<KeyValuePair<string, string>> GetTraits(IAttributeInfo traitAttribute)
    {
        string id = traitAttribute.GetConstructorArguments().Cast<string>().Single();
        yield return new KeyValuePair<string, string>("Rule", id);
    }
}
