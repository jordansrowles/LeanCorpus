using Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Client;

/// <summary>Builds typed <see cref="IntervalsRule"/> messages for <see cref="Queries.Intervals"/>.</summary>
public static class IntervalRules
{
    /// <summary>Matches the analysed terms of <paramref name="text"/> within <paramref name="maxGaps"/> positions.</summary>
    public static IntervalsRule Match(string text, bool ordered = true, int maxGaps = 0) =>
        new() { Match = new IntervalsMatchRule { Text = text, Ordered = ordered, MaxGaps = maxGaps } };

    /// <summary>Matches where any of the rules matches.</summary>
    public static IntervalsRule AnyOf(params IEnumerable<IntervalsRule> rules)
    {
        IntervalsAnyOfRule rule = new();
        rule.Rules.AddRange(rules);
        return new IntervalsRule { AnyOf = rule };
    }

    /// <summary>Matches where every rule matches within <paramref name="maxGaps"/> positions; -1 means no limit.</summary>
    public static IntervalsRule AllOf(IEnumerable<IntervalsRule> rules, bool ordered = true, int maxGaps = -1)
    {
        IntervalsAllOfRule rule = new() { Ordered = ordered, MaxGaps = maxGaps };
        rule.Rules.AddRange(rules);
        return new IntervalsRule { AllOf = rule };
    }
}
