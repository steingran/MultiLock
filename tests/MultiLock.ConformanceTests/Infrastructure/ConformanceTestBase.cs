using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit.Sdk;

namespace MultiLock.ConformanceTests.Infrastructure;

/// <summary>
/// Runs a conformance rule, and reports a rule that the provider is known to break as skipped.
/// </summary>
public abstract class ConformanceTestBase
{
    private static readonly IReadOnlyDictionary<string, KnownDeviation> none = new Dictionary<string, KnownDeviation>();

    /// <summary>
    /// Gets the rules that the provider is known to break, by rule ID. Each entry is a bug or a gap to
    /// fix in the provider; remove the entry when the provider is fixed.
    /// </summary>
    protected virtual IReadOnlyDictionary<string, KnownDeviation> KnownDeviations => none;

    /// <summary>
    /// Runs the rule of the calling test.
    /// </summary>
    /// <param name="rule">The checks of the rule.</param>
    /// <param name="testName">The name of the calling test; the compiler fills it in.</param>
    /// <returns>A task that completes when the rule has run.</returns>
    protected async Task RunRuleAsync(Func<Task> rule, [CallerMemberName] string testName = "")
    {
        string ruleId = GetType().GetMethod(testName)?.GetCustomAttribute<RuleAttribute>()?.Id
            ?? throw new InvalidOperationException($"The test {testName} has no [Rule] attribute.");

        if (!KnownDeviations.TryGetValue(ruleId, out KnownDeviation? deviation))
        {
            await rule();
            return;
        }

        try
        {
            await rule();
        }
        catch (Exception ex) when (ex is not Xunit.SkipException)
        {
            string firstLine = ex.Message.Split('\n', 2)[0].Trim();
            throw new Xunit.SkipException($"Known deviation from {ruleId}: {deviation.Reason} [{ex.GetType().Name}: {firstLine}]");
        }

        if (deviation.Strict)
        {
            throw new XunitException(
                $"{ruleId} passes now, but {GetType().Name} lists it as a known deviation. " +
                "If the provider was fixed, remove the entry from KnownDeviations.");
        }
    }
}
