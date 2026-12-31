using System;
using System.Collections.Generic;

namespace MelvorAgentBridge;

/// <summary>One recipe input: bank (or wallet) count and the quantity one craft consumes.</summary>
public readonly record struct RunoutCost(string Id, long Have, long PerCraft);

/// <summary>
/// Read-only run-out of the active crafting batch. crafts_left is the guaranteed lower bound
/// (preservation can only make the batch last longer). eta_s is the no-skip duration of those
/// guaranteed crafts; null when interval, steps, or remaining steps of the current craft are unknown.
/// </summary>
public sealed class RunoutSnapshot
{
    public long CraftsLeft { get; init; }
    public string? LimitingInput { get; init; }
    public IReadOnlyList<RunoutCost> Inputs { get; init; } = Array.Empty<RunoutCost>();
    public double? EtaS { get; init; }
}

/// <summary>
/// Pure run-out math. No game types: unit-tested without Melvor Idle 2.
/// Gathering with no input cap returns null. Never estimates preservation, doubling, or step-skip.
/// </summary>
public static class RunoutMath
{
    /// <summary>
    /// crafts_left = min over inputs of floor(have / per_craft). limiting_input is the first input
    /// that reaches that minimum. eta_s is set only when interval, steps, remaining steps of the
    /// current craft, and cycle_s_left are all known exactly.
    /// </summary>
    public static RunoutSnapshot? Compute(
        IReadOnlyList<RunoutCost>? inputs,
        double? intervalS,
        int? stepsPerCraft,
        int? remainingStepsThisCraft,
        double? cycleSLeft)
    {
        if (inputs == null || inputs.Count == 0) return null;

        long crafts = long.MaxValue;
        string? limiting = null;
        foreach (RunoutCost i in inputs)
        {
            if (string.IsNullOrEmpty(i.Id) || i.PerCraft <= 0 || i.Have < 0) return null;
            long n = i.Have / i.PerCraft;
            if (n < crafts)
            {
                crafts = n;
                limiting = i.Id;
            }
        }
        if (crafts == long.MaxValue) return null;

        return new RunoutSnapshot
        {
            CraftsLeft = crafts,
            LimitingInput = limiting,
            Inputs = inputs,
            EtaS = Eta(crafts, intervalS, stepsPerCraft, remainingStepsThisCraft, cycleSLeft),
        };
    }

    /// <summary>
    /// Seconds until the guaranteed crafts finish, assuming no step skips.
    /// Current craft: cycle_s_left plus the other remaining steps. Later crafts: full steps × interval.
    /// </summary>
    public static double? Eta(
        long craftsLeft,
        double? intervalS,
        int? stepsPerCraft,
        int? remainingStepsThisCraft,
        double? cycleSLeft)
    {
        if (craftsLeft < 0) return null;
        if (craftsLeft == 0) return 0;
        if (intervalS is not > 0 || stepsPerCraft is not >= 1) return null;
        if (remainingStepsThisCraft is not >= 1 || remainingStepsThisCraft > stepsPerCraft) return null;
        if (cycleSLeft is not >= 0) return null;

        double current = cycleSLeft.Value + (remainingStepsThisCraft.Value - 1) * intervalS.Value;
        double rest = (craftsLeft - 1) * stepsPerCraft.Value * intervalS.Value;
        return Math.Round(current + rest, 2);
    }

    /// <summary>Maps a game stop to out_of_inputs, user_stopped, or unknown. Never guesses.</summary>
    public static string StopReason(bool? canAffordNextCraft, bool queueStop, bool bridgeStop)
    {
        if (canAffordNextCraft == false) return "out_of_inputs";
        if (queueStop || bridgeStop) return "user_stopped";
        return "unknown";
    }
}
