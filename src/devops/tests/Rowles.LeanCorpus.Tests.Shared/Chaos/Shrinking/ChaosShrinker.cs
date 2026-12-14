using Rowles.LeanCorpus.Tests.Shared.Chaos.Mutations;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;

namespace Rowles.LeanCorpus.Tests.Shared.Chaos.Shrinking;

/// <summary>
/// Semantic shrinking for replay envelopes. Candidates remove steps, rules and commands, reduce
/// lengths, payloads, occurrences and byte counts, move offsets towards field boundaries and
/// merge segments. Each candidate is strictly smaller, so the minimiser terminates.
/// </summary>
internal static class ChaosShrinker
{
    /// <summary>Yields strictly smaller candidates, most aggressive first.</summary>
    /// <param name="replay">The failing replay.</param>
    /// <param name="boundaries">Field start offsets in the original input, used as offset targets.</param>
    internal static IEnumerable<ChaosReplayEnvelope> Candidates(ChaosReplayEnvelope replay, IReadOnlyList<int>? boundaries = null)
    {
        boundaries ??= [];
        for (int i = 0; i < replay.Steps.Length; i++)
            yield return replay with { Steps = Without(replay.Steps, i) };

        for (int i = 0; i < replay.Steps.Length; i++)
        {
            foreach (var step in Smaller(replay.Steps[i], boundaries))
                yield return replay with { Steps = Replace(replay.Steps, i, step) };
        }

        for (int i = 0; i < replay.SegmentEnds.Length; i++)
            yield return replay with { SegmentEnds = Without(replay.SegmentEnds, i) };

        if (replay.Commands is { } commands)
        {
            for (int i = 0; i < commands.Length; i++)
                yield return replay with { Commands = Without(commands, i) };
            for (int i = 0; i < commands.Length; i++)
            {
                foreach (string command in SmallerCommand(commands[i]))
                    yield return replay with { Commands = Replace(commands, i, command) };
            }
        }

        if (replay.Io is { } io)
        {
            if (io.Budget is long budget && budget > 0)
                yield return replay with { Io = io with { Budget = budget / 2 } };
            for (int i = 0; i < io.Rules.Length; i++)
                yield return replay with { Io = io with { Rules = Without(io.Rules, i) } };
            for (int i = 0; i < io.Rules.Length; i++)
            {
                foreach (var rule in SmallerRule(io.Rules[i]))
                    yield return replay with { Io = io with { Rules = Replace(io.Rules, i, rule) } };
            }
        }
    }

    /// <summary>
    /// Greedily applies candidates while <paramref name="reproduces"/> holds. The predicate must
    /// compare the observed failure, not merely detect one, so that shrinking keeps the original
    /// fault. Candidates that throw are treated as not reproducing.
    /// </summary>
    internal static ChaosReplayEnvelope Minimise(
        ChaosReplayEnvelope replay,
        Func<ChaosReplayEnvelope, bool> reproduces,
        IReadOnlyList<int>? boundaries = null,
        int maximumAttempts = 10_000)
    {
        int attempts = 0;
        bool improved = true;
        while (improved && attempts < maximumAttempts)
        {
            improved = false;
            foreach (var candidate in Candidates(replay, boundaries))
            {
                if (++attempts > maximumAttempts)
                    break;
                bool result;
                try { result = reproduces(candidate); }
                catch (InvalidDataException) { result = false; }
                if (!result)
                    continue;
                replay = candidate;
                improved = true;
                break;
            }
        }
        return replay;
    }

    private static IEnumerable<ByteMutation> Smaller(ByteMutation step, IReadOnlyList<int> boundaries)
    {
        // Move the offset to the start of its field, then towards the start of the input.
        int boundary = boundaries.Where(value => value < step.Offset).DefaultIfEmpty(0).Max();
        if (boundary < step.Offset && step.Kind != MutationKind.Append)
            yield return step with { Offset = boundary };
        if (step.Offset > 0 && step.Kind != MutationKind.Append)
            yield return step with { Offset = step.Offset / 2 };

        switch (step.Kind)
        {
            case MutationKind.FlipBit when step.Payload is [> 0]:
                yield return step with { Payload = [0] };
                break;
            case MutationKind.Overwrite or MutationKind.Delete or MutationKind.Duplicate when step.Length > 1:
                int length = step.Length / 2;
                yield return step with
                {
                    Length = length,
                    Payload = step.Kind == MutationKind.Overwrite ? step.Payload[..length] : step.Payload
                };
                break;
            case MutationKind.Insert or MutationKind.Append when step.Payload.Length > 1:
                yield return step with { Payload = step.Payload[..(step.Payload.Length / 2)] };
                break;
        }
        if (step.Kind is MutationKind.Overwrite or MutationKind.Insert or MutationKind.Append &&
            step.Payload.Any(value => value != 0))
            yield return step with { Payload = new byte[step.Payload.Length] };
    }

    private static IEnumerable<ChaosIoRule> SmallerRule(ChaosIoRule rule)
    {
        if (rule.Occurrence > 1)
            yield return rule with { Occurrence = 1 };
        if (rule.Bytes > 0)
            yield return rule with { Bytes = rule.Bytes / 2 };
        if (rule.Start is not null || rule.End is not null)
            yield return rule with { Start = null, End = null };
    }

    // Commands use Name(argument, ...). Integer arguments shrink towards zero.
    private static IEnumerable<string> SmallerCommand(string command)
    {
        int open = command.IndexOf('(');
        if (open < 0 || !command.EndsWith(')'))
            yield break;
        string[] arguments = command[(open + 1)..^1].Split(',', StringSplitOptions.TrimEntries);
        for (int i = 0; i < arguments.Length; i++)
        {
            if (!int.TryParse(arguments[i], out int value) || value <= 0)
                continue;
            var copy = arguments.ToArray();
            copy[i] = (value / 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
            yield return $"{command[..open]}({string.Join(", ", copy)})";
        }
    }

    private static T[] Without<T>(T[] items, int index) => [.. items[..index], .. items[(index + 1)..]];

    private static T[] Replace<T>(T[] items, int index, T item)
    {
        var copy = items.ToArray();
        copy[index] = item;
        return copy;
    }
}
