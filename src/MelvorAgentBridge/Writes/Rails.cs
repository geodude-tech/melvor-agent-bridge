using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace MelvorAgentBridge.Writes;

/// <summary>
/// The answer to "may this write happen?". Code 200 = allowed (or a no-op); 400 bad arguments; 403 a rail refuses
/// it (owner's call); 404 unknown id; 422 the game state does not allow it now (requirements, cost, knowledge).
/// </summary>
public sealed class Decision
{
    public int Code { get; private set; } = 200;
    public string? Rule { get; private set; }
    public string? Message { get; private set; }
    public bool Ok => Code == 200;
    /// <summary>Allowed, but there is nothing to change (already running, already unlocked...).</summary>
    public bool NoOp { get; private set; }
    public List<string> Checks { get; } = new();
    public Dictionary<string, object?> Would { get; } = new();

    public static Decision Refuse(int code, string rule, string message) => new() { Code = code, Rule = rule, Message = message };
    public Decision Fail(int code, string rule, string message) { Code = code; Rule = rule; Message = message; return this; }
    public Decision Pass(string check) { Checks.Add(check); return this; }
    public Decision Nothing(string message) { NoOp = true; Message = message; return this; }
}

/// <summary>
/// Compiled-in rules for every write. Pure functions over plain facts (no game types), so every rule is unit
/// tested without the game. The config can extend deny lists and lower caps; it cannot remove these rules.
/// </summary>
public static class Rails
{
    public const string Ns = "MelvorBase:";
    public static string Full(string id) => id.Contains(':') ? id : Ns + id;
    public static string Short(string id) => id.StartsWith(Ns, StringComparison.Ordinal) ? id[Ns.Length..] : id;

    // ---------------------------------------------------------------- skills
    /// <summary>Non-combat action skills /skill/start may start. Everything else is refused.</summary>
    public static readonly IReadOnlyList<string> StartableSkills = new[]
    {
        "Woodcutting", "Mining", "Fishing", "Firemaking", "Cooking", "Smithing", "Crafting", "Fletching",
        "Runecrafting", "Herblore", "Beastcrafting", "Agility", "Hunting", "Astrology",
    };
    static readonly string[] CombatSkills = { "Attack", "Strength", "Defence", "Ranged", "Magic", "Hitpoints", "Prayer", "Slayer", "Combat" };
    public const double MaxStopAfterSeconds = 24 * 3600;

    public static Decision CheckSkill(string? skill)
    {
        if (string.IsNullOrWhiteSpace(skill)) return Decision.Refuse(400, "args", "skill is required");
        string s = Short(skill.Trim());
        string? known = StartableSkills.FirstOrDefault(x => x.Equals(s, StringComparison.OrdinalIgnoreCase));
        if (s.Equals("Thieving", StringComparison.OrdinalIgnoreCase)) return Decision.Refuse(403, "thieving_off", "Thieving is off until the owner says otherwise");
        if (s.Equals("Farming", StringComparison.OrdinalIgnoreCase)) return Decision.Refuse(403, "farming_automations", "Farming is left to the in-game automations");
        if (CombatSkills.Any(x => x.Equals(s, StringComparison.OrdinalIgnoreCase))) return Decision.Refuse(403, "combat", "combat is never started by the bridge");
        if (known == null) return Decision.Refuse(403, "not_allowlisted", $"{s} is not a startable non-combat skill; allowed: {string.Join(", ", StartableSkills)}");
        var d = new Decision().Pass($"skill {known} is on the non-combat allowlist");
        d.Would["skill"] = known;
        return d;
    }

    public static Decision CheckStopAfter(double? seconds)
    {
        var d = new Decision();
        if (seconds == null) return d;
        if (double.IsNaN(seconds.Value) || seconds.Value < 1 || seconds.Value > MaxStopAfterSeconds)
            return d.Fail(400, "args", $"stop_after is seconds, 1..{MaxStopAfterSeconds}");
        return d.Pass($"stop_after {seconds.Value:0} s (the bridge stops this action then, only if it is still the one running)");
    }

    // ---------------------------------------------------------------- shop
    public sealed record ItemCost(string Item, long Need, long Have);
    public sealed record ShopFacts(
        string Id, string Category, string Subcategory, bool IsUpgrade, bool AlreadyPurchased, bool RequirementsMet,
        long GoldCost, IReadOnlyList<(string Currency, long Amount)> OtherCurrencyCosts, IReadOnlyList<ItemCost> ItemCosts,
        IReadOnlyList<string> GearProvided, long Gold, int GameCappedQty);

    static readonly Dictionary<string, string> DeniedShopCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["BankSlots"] = "bank slots are the owner's call",
        ["Combat"] = "combat upgrades are the owner's call",
        ["Slayer"] = "slayer (combat) purchases are the owner's call",
        ["Quests"] = "quest rewards are combat gear: the owner's call",
        ["ThievingUpgrades"] = "Thieving is off",
    };
    static readonly (Regex Pattern, string Why)[] DeniedShopIds =
    {
        (new Regex(@"^BankSpace", RegexOptions.IgnoreCase), "bank slots are the owner's call"),
        (new Regex(@"^Farmhand", RegexOptions.IgnoreCase), "Farmhand is an account-wide buy: the owner's call"),
        (new Regex(@"Cookstation$", RegexOptions.IgnoreCase), "cookstations are the owner's call"),
        (new Regex(@"FirePit$", RegexOptions.IgnoreCase), "fire pits are the owner's call"),
        (new Regex(@"Wine", RegexOptions.IgnoreCase), "wine is the owner's call"),
        (new Regex(@"^UnlockBonfire$", RegexOptions.IgnoreCase), "Unlock Bonfire is the owner's call"),
        (new Regex(@"Loadout|AutoEat|SlayerPermit|CombatToolbelt", RegexOptions.IgnoreCase), "combat upgrades are the owner's call"),
    };

    public static Decision CheckShop(ShopFacts f, int qty, long? maxGold, BridgeConfig c)
    {
        var d = new Decision();
        string id = Short(f.Id);
        d.Would["purchase"] = id;
        d.Would["qty"] = qty;
        if (maxGold == null || maxGold <= 0) return d.Fail(400, "args", "max_gold is required (the most gold this call may spend)");
        if (qty < 1) return d.Fail(400, "args", "qty must be >= 1");
        if (qty > c.ShopMaxQty) return d.Fail(403, "qty_cap", $"qty {qty} is over the per-call cap {c.ShopMaxQty}");
        if (f.IsUpgrade && qty != 1) return d.Fail(403, "qty_cap", "upgrades are bought one at a time");
        d.Pass($"qty {qty} within cap {c.ShopMaxQty}");

        if (DeniedShopCategories.TryGetValue(Short(f.Category), out string? why)) return d.Fail(403, "needs_owner", why + $" (category {Short(f.Category)})");
        foreach (var (p, w) in DeniedShopIds) if (p.IsMatch(id)) return d.Fail(403, "needs_owner", w + $" ({id})");
        if (c.ShopDenyIds.Any(x => Short(x).Equals(id, StringComparison.OrdinalIgnoreCase))) return d.Fail(403, "needs_owner", $"{id} is on the config deny list");
        if (f.GearProvided.Count > 0) return d.Fail(403, "needs_owner", "it provides combat gear (" + string.Join(", ", f.GearProvided.Select(Short)) + "): the owner's call");
        if (f.OtherCurrencyCosts.Count > 0) return d.Fail(403, "needs_owner", "it costs " + string.Join(", ", f.OtherCurrencyCosts.Select(x => $"{x.Amount} {Short(x.Currency)}")) + ": only gold and items are spent by the bridge");
        d.Pass($"category {Short(f.Category)}/{Short(f.Subcategory)} is not owner-only, provides no gear");

        long total = checked(f.GoldCost * qty);
        d.Would["gold_cost"] = total;
        d.Would["gold_before"] = f.Gold;
        d.Would["gold_after"] = f.Gold - total;
        d.Would["item_costs"] = f.ItemCosts.Select(x => (object?)new Dictionary<string, object?> { ["item"] = Short(x.Item), ["need"] = x.Need * qty, ["have"] = x.Have }).ToList();
        if (total > maxGold) return d.Fail(403, "max_gold", $"costs {total} gp, over this call's max_gold {maxGold}");
        if (total > c.ShopMaxGoldPerCall) return d.Fail(403, "gold_cap", $"costs {total} gp, over the config cap {c.ShopMaxGoldPerCall} gp per call");
        d.Pass($"{total} gp within max_gold {maxGold} and cap {c.ShopMaxGoldPerCall}");

        if (f.IsUpgrade && f.AlreadyPurchased) return d.Nothing("already purchased");
        if (!f.RequirementsMet) return d.Fail(422, "requirements", "its requirements are not met");
        if (f.GameCappedQty < qty) return d.Fail(422, "buy_limit", $"the game allows {f.GameCappedQty} more");
        if (f.Gold < total) return d.Fail(422, "not_affordable", $"needs {total} gp, have {f.Gold}");
        var shortItems = f.ItemCosts.Where(x => x.Have < x.Need * qty).ToList();
        if (shortItems.Count > 0) return d.Fail(422, "not_affordable", "missing " + string.Join(", ", shortItems.Select(x => $"{Short(x.Item)} {x.Have}/{x.Need * qty}")));
        return d.Pass("requirements met and affordable");
    }

    // ---------------------------------------------------------------- bank sell
    public sealed record SellFacts(string ItemId, bool Exists, bool IsGear, bool Locked, long Held, long PricePerItem);
    static readonly string[] AlwaysKept = { "MahoganyLog" };

    public static Decision CheckSell(SellFacts f, long qty, long keep, BridgeConfig c)
    {
        var d = new Decision();
        string id = Short(f.ItemId);
        d.Would["item"] = id;
        d.Would["qty"] = qty;
        if (qty < 1) return d.Fail(400, "args", "qty must be >= 1");
        if (keep < 0) return d.Fail(400, "args", "keep must be >= 0");
        if (qty > c.SellMaxQtyPerCall) return d.Fail(403, "qty_cap", $"qty {qty} is over the per-call cap {c.SellMaxQtyPerCall}");
        if (AlwaysKept.Contains(id, StringComparer.OrdinalIgnoreCase)) return d.Fail(403, "never_sell", $"{id} is never sold");
        if (c.SellDenyIds.Any(x => Short(x).Equals(id, StringComparison.OrdinalIgnoreCase))) return d.Fail(403, "never_sell", $"{id} is on the config deny list");
        long floor = keep;
        if (f.IsGear)
        {
            int? gearKeep = c.SellGearKeep.FirstOrDefault(kv => Short(kv.Key).Equals(id, StringComparison.OrdinalIgnoreCase)) is { Key: not null } kv2 ? Math.Max(1, kv2.Value) : null;
            if (gearKeep == null) return d.Fail(403, "never_sell_gear", $"{id} is equipment: never sold");
            floor = Math.Max(floor, gearKeep.Value);
            d.Pass($"{id} is a spare-gear exception; keeps at least {gearKeep}");
        }
        d.Pass($"qty within cap {c.SellMaxQtyPerCall}; not on a deny list");
        if (!f.Exists) return d.Fail(404, "unknown_item", $"no item {id}");
        d.Would["held"] = f.Held;
        d.Would["keep"] = floor;
        d.Would["gold_gain_estimate"] = f.PricePerItem * qty;
        if (f.Locked) return d.Fail(422, "locked", $"{id} is locked in the bank");
        if (f.Held - qty < floor) return d.Fail(f.IsGear ? 403 : 422, f.IsGear ? "keep_last" : "keep", $"would leave {f.Held - qty}, must keep {floor}");
        if (f.PricePerItem <= 0) return d.Fail(422, "no_price", $"{id} sells for nothing");
        return d.Pass($"holds {f.Held}, keeps {f.Held - qty} >= {floor}");
    }

    // ---------------------------------------------------------------- astrology
    public const int MaxNodesPerCall = 16;
}
