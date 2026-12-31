using System;
using System.Collections.Generic;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.ArtisanAction;
using GamesByMalcs.Melvor2.Components.CraftingAction;
using GamesByMalcs.Melvor2.Components.CurrencyWallets;
using GamesByMalcs.Melvor2.Core;
using GamesByMalcs.Melvor2.Data;
using GamesByMalcs.Melvor2.Data.Currencies;
using GamesByMalcs.Melvor2.Data.Items;
using GamesByMalcs.Melvor2.Entities;
using GamesByMalcs.Melvor2.Entities.Bank;
using GamesByMalcs.Melvor2.Entities.Cooking;
using GamesByMalcs.Melvor2.Entities.Firemaking;
using GamesByMalcs.Melvor2.Entities.Herblore;
using GamesByMalcs.Melvor2.Stats.Nodes;

namespace MelvorAgentBridge;

/// <summary>
/// Reads the active action's recipe costs and live bank counts, then asks <see cref="RunoutMath"/>
/// for crafts_left / eta_s. Main thread. Read-only. Gathering, combat, and anything whose costs
/// or interval cannot be read exactly return null.
/// </summary>
public static class RunoutReader
{
    public static RunoutSnapshot? For(Game g, ActionComponent a)
    {
        try
        {
            if (IsCombat(a)) return null;
            BankEntity? bank = Bank(g);
            if (bank == null) return null;
            IActiveCraftingRecipe? recipe = CurrentRecipe(a);
            if (recipe?.Stats == null) return null;
            return FromStats(a, recipe, bank);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>True when the stopped action's recipe cannot pay for another craft. Null if unknown.</summary>
    public static bool? CanAffordNextCraft(Game g, ActionComponent a)
    {
        try
        {
            if (IsCombat(a)) return null;
            BankEntity? bank = Bank(g);
            IActiveCraftingRecipe? recipe = CurrentRecipe(a);
            if (bank == null || recipe?.Stats == null) return null;
            List<RunoutCost>? inputs = Costs(recipe.Stats, bank);
            if (inputs == null || inputs.Count == 0) return null;
            foreach (RunoutCost i in inputs)
                if (i.Have < i.PerCraft) return false;
            return true;
        }
        catch
        {
            return null;
        }
    }

    static bool IsCombat(ActionComponent a)
    {
        string id = a.Entity.Id;
        return id.Contains("Combat", StringComparison.OrdinalIgnoreCase)
            || id.EndsWith(":Attack", StringComparison.Ordinal)
            || id.EndsWith(":Strength", StringComparison.Ordinal)
            || id.EndsWith(":Defence", StringComparison.Ordinal)
            || id.EndsWith(":Ranged", StringComparison.Ordinal)
            || id.EndsWith(":Magic", StringComparison.Ordinal)
            || id.EndsWith(":Hitpoints", StringComparison.Ordinal)
            || id.EndsWith(":Prayer", StringComparison.Ordinal)
            || id.EndsWith(":Slayer", StringComparison.Ordinal);
    }

    static BankEntity? Bank(Game g) =>
        g.Entities.TryGetObjectById("MelvorBase:Bank", out GameEntity? e) ? e as BankEntity : null;

    static IActiveCraftingRecipe? CurrentRecipe(ActionComponent a) => a switch
    {
        ArtisanActionComponent c => c.CreatingRecipe ?? c.SelectedRecipe,
        CookingActionComponent c => c.CreatingRecipe ?? c.SelectedRecipe,
        FiremakingActionComponent c => c.CreatingRecipe ?? c.SelectedRecipe,
        HerbloreActionComponent c => c.CreatingRecipe ?? c.SelectedRecipe,
        _ => null,
    };

    static RunoutSnapshot? FromStats(ActionComponent a, IActiveCraftingRecipe recipe, BankEntity bank)
    {
        ICraftingActionStats stats = recipe.Stats;
        List<RunoutCost>? inputs = Costs(stats, bank);
        if (inputs == null) return null;

        double? intervalS = IntervalSeconds(stats);
        int? steps = Steps(stats);
        int? remaining = RemainingSteps(steps);
        double? cycleLeft = CycleLeftSeconds(a);
        return RunoutMath.Compute(inputs, intervalS, steps, remaining, cycleLeft);
    }

    static List<RunoutCost>? Costs(ICraftingActionStats stats, BankEntity bank)
    {
        if (stats.ItemCost == null && stats.CurrencyCost == null) return null;
        var list = new List<RunoutCost>();
        if (stats.ItemCost != null)
        {
            foreach (ValueStatNode<ItemQuantity> node in stats.ItemCost.Values)
            {
                ItemQuantity? q = node.Value;
                if (q?.Item == null || q.Quantity <= 0) continue;
                list.Add(new RunoutCost(EventFeed.Short(q.Item.Id)!, bank.Inventory.GetQuantity(q.Item), q.Quantity));
            }
        }
        if (stats.CurrencyCost != null)
        {
            foreach (ValueStatNode<CurrencyQuantity> node in stats.CurrencyCost.Values)
            {
                CurrencyQuantity? q = node.Value;
                if (q?.Currency == null || q.Quantity <= 0) continue;
                list.Add(new RunoutCost(EventFeed.Short(q.Currency.Id)!, Wallet(bank, q.Currency.Id), q.Quantity));
            }
        }
        return list.Count == 0 ? null : list;
    }

    static long Wallet(BankEntity bank, string id)
    {
        foreach (KeyValuePair<Currency, IReadOnlyCurrencyStack> kv in bank.Wallet.Stacks)
            if (kv.Key.Id == id) return kv.Value.Quantity;
        return 0;
    }

    static double? IntervalSeconds(ICraftingActionStats stats)
    {
        try
        {
            double ms = stats.Interval.Value;
            return ms > 0 && double.IsFinite(ms) ? ms / 1000.0 : null;
        }
        catch { return null; }
    }

    static int? Steps(ICraftingActionStats stats)
    {
        try
        {
            if (stats is ArtisanActionStats artisan)
            {
                double v = artisan.Steps.Value;
                if (!double.IsFinite(v) || v < 1) return null;
                return Math.Max(1, (int)Math.Floor(v));
            }
            // Cooking, Firemaking: one interval per craft when the game does not expose Steps.
            if (stats is CookingActionStats or FiremakingActionStats) return 1;
            // Herblore is multi-stage (prepare / heat / stir / bottle): remaining work is not a single Steps count.
            if (stats is HerbloreActionStats) return null;
            return 1;
        }
        catch { return null; }
    }

    /// <summary>
    /// Remaining steps of the craft in progress. A 1-step recipe always has one step left.
    /// A multi-step recipe's remaining-step counter is not a documented public getter on this
    /// build's crafting types, so eta_s stays null rather than guessing how far the craft has gone.
    /// crafts_left is still reported from bank counts.
    /// </summary>
    static int? RemainingSteps(int? steps) => steps == 1 ? 1 : null;

    static double? CycleLeftSeconds(ActionComponent a)
    {
        try
        {
            if (a.IsTimerIndeterminate || a.ActionTimer is not { } t || Constants.TicksPerSecond <= 0) return null;
            return Math.Round((double)t.TicksLeft / Constants.TicksPerSecond, 2);
        }
        catch { return null; }
    }
}
