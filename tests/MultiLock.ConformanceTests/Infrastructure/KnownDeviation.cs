namespace MultiLock.ConformanceTests.Infrastructure;

/// <summary>
/// A rule that a provider is known to break, with the reason. The test of such a rule is reported
/// as skipped while the provider breaks it, so that the suite stays green and the gap stays visible.
/// </summary>
/// <param name="Reason">What the provider does wrong, and where.</param>
/// <param name="Strict">
/// True to fail the test when the rule passes, so that a fixed provider gets its deviation removed.
/// Set it to false only for a rule about a race that the provider can win by chance.
/// </param>
public sealed record KnownDeviation(string Reason, bool Strict = true);
