using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.ArtisanAction;
using GamesByMalcs.Melvor2.Components.CraftingAction;
using GamesByMalcs.Melvor2.Components.Equipment;
using GamesByMalcs.Melvor2.Components.CombatFood;
using GamesByMalcs.Melvor2.Components.Toolbelt;
using GamesByMalcs.Melvor2.Components.Shop;
using GamesByMalcs.Melvor2.Core.InventoryWalletTransactions;
using GamesByMalcs.Melvor2.Data;
using GamesByMalcs.Melvor2.Data.Items;
using GamesByMalcs.Melvor2.Entities;
using GamesByMalcs.Melvor2.Entities.Agility;
using GamesByMalcs.Melvor2.Entities.Astrology;
using GamesByMalcs.Melvor2.Entities.Bank;
using GamesByMalcs.Melvor2.Entities.Beastcrafting;
using GamesByMalcs.Melvor2.Entities.Cooking;
using GamesByMalcs.Melvor2.Entities.Crafting;
using GamesByMalcs.Melvor2.Entities.Firemaking;
using GamesByMalcs.Melvor2.Entities.Fishing;
using GamesByMalcs.Melvor2.Entities.Fletching;
using GamesByMalcs.Melvor2.Entities.Herblore;
using GamesByMalcs.Melvor2.Entities.Hunting;
using GamesByMalcs.Melvor2.Entities.Mining;
using GamesByMalcs.Melvor2.Entities.Runecrafting;
using GamesByMalcs.Melvor2.Entities.Shop;
using GamesByMalcs.Melvor2.Entities.Smithing;
using GamesByMalcs.Melvor2.Entities.Woodcutting;

namespace MelvorAgentBridge.Writes;

/// <summary>
/// The six allowlisted writes. Each Prepare only reads (and decides); each Apply makes the game's own UI-level
/// calls and nothing else: StudyConstellation, UnlockMinorNode/UnlockMajorNode, Select*/SetCurrentLocation +
/// TryStart/TryStop/StartTracking on non-combat skills, ActiveActionManager.TryStopActive,
/// ShopComponent.ProcessPurchase, ItemSaleComponent.SellItem. Main thread only (called through WriteDispatcher).
/// tests/Verify checks that no other state-changing game member is referenced anywhere in the bridge.
/// </summary>
public static class GameWrites
{
    public static IWriteEndpoint[] All() => new IWriteEndpoint[]
    {
        new Endpoint("/astrology/study", new[] { "constellation" }, (g, a) => Study(g, Arg(a, "constellation"), null)),
        new Endpoint("/astrology/unlock", new[] { "constellation", "node" }, Unlock),
        new Endpoint("/skill/start", new[] { "skill", "target", "recipe", "location", "action", "stop_after" }, Start),
        new Endpoint("/skill/stop", new[] { "force" }, Stop),
        new Endpoint("/shop/buy", new[] { "purchase_id", "qty", "max_gold" }, Buy),
        new Endpoint("/bank/sell", new[] { "item", "qty", "keep" }, Sell),
    };

    sealed class Endpoint : IWriteEndpoint
    {
        readonly Func<Game, JsonElement, Prepared> _prepare;
        public Endpoint(string route, string[] fields, Func<Game, JsonElement, Prepared> prepare) { Route = route; Fields = fields; _prepare = prepare; }
        public string Route { get; }
        public IReadOnlyCollection<string> Fields { get; }
        public Prepared Prepare(object game, JsonElement args) => _prepare((Game)game, args);
    }

    // ---------------------------------------------------------------- helpers
    static string S(string id) => Rails.Short(id);
    static string F(string id) => Rails.Full(id);
    static Prepared No(Decision d) => new() { Decision = d };
    static Prepared No(int code, string rule, string msg) => new() { Decision = Decision.Refuse(code, rule, msg) };

    static string? Arg(JsonElement a, string k) => a.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Trim() is { Length: > 0 } s ? s : null;
    static bool Num(JsonElement a, string k, out double? value)
    {
        value = null;
        if (!a.TryGetProperty(k, out var v) || v.ValueKind == JsonValueKind.Null) return true;
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out double d)) return false;
        value = d;
        return true;
    }
    static bool WholeNum(JsonElement a, string k, out long? value)
    {
        value = null;
        if (!Num(a, k, out double? d)) return false;
        if (d == null) return true;
        if (d.Value != Math.Floor(d.Value) || Math.Abs(d.Value) > 1e15) return false;
        value = (long)d.Value;
        return true;
    }

    static T? Entity<T>(Game g, string id) where T : GameEntity => g.Entities.TryGetObjectById(id, out GameEntity? e) ? e as T : null;

    static BankEntity Bank(Game g) => Entity<BankEntity>(g, "MelvorBase:Bank") ?? throw new InvalidOperationException("bank not found");

    static long Gold(Game g)
    {
        foreach (var kv in Bank(g).Wallet.Stacks) if (kv.Key.Id == "MelvorBase:GoldPieces") return kv.Value.Quantity;
        return 0;
    }

    static List<object?> Active(Game g) => g.ActionManager.ActiveActions
        .Select(a => (object?)new Dictionary<string, object?> { ["skill"] = S(a.Entity.Id), ["target"] = a.CurrentDescription is { } d ? S(d.Id) : null, ["started"] = a.IsStarted })
        .ToList();

    static List<string> Known(IEnumerable<string> ids) => ids.Select(S).Take(60).ToList();

    static bool IsGear(Item it) =>
        it.Capabilities.Contains<EquipmentCapability>() || it.Capabilities.Contains<WeaponCapability>() || it.Capabilities.Contains<ToolbeltCapability>();

    // ---------------------------------------------------------------- astrology
    static Prepared Study(Game g, string? constellation, double? stopAfter)
    {
        if (constellation == null) return No(400, "args", "constellation is required");
        AstrologyActionComponent? a = Entity<AstrologyEntity>(g, "MelvorBase:Astrology")?.Action;
        if (a == null) return No(500, "missing", "astrology not found");
        ActiveAstrologyConstellation? c = a.ActiveConstellations.Values.FirstOrDefault(x => x.Constellation.Id == F(constellation));
        if (c == null) return No(404, "unknown_target", "no constellation " + constellation + "; known: " + string.Join(", ", Known(a.ActiveConstellations.Keys.Select(k => k.Id))));
        var d = new Decision();
        d.Would["skill"] = "Astrology";
        d.Would["constellation"] = S(c.Constellation.Id);
        d.Would["currently_studying"] = a.StudiedConstellation is { } st ? S(st.Constellation.Id) : null;
        d.Would["active_now"] = Active(g);
        if (!c.Constellation.Requirements.AreMet) return No(d.Fail(422, "requirements", "its requirements are not met"));
        d.Pass("requirements met");
        if (ReferenceEquals(a.StudiedConstellation, c) && a.IsStarted) return No(d.Nothing("already studying it"));
        return new Prepared
        {
            Decision = d,
            Apply = () =>
            {
                StopAfter.Cancel("a new action was started");
                // StudyConstellation on the constellation already studied would toggle it off: only start it then.
                if (!ReferenceEquals(a.StudiedConstellation, c)) a.StudyConstellation(c);
                if (ReferenceEquals(a.StudiedConstellation, c) && !a.IsStarted) a.TryStart();
                bool ok = ReferenceEquals(a.StudiedConstellation, c) && a.IsStarted;
                if (ok && stopAfter != null) StopAfter.Schedule(g, a, () => ReferenceEquals(a.StudiedConstellation, c), "Astrology", c.Constellation.Id, stopAfter.Value);
                return new Dictionary<string, object?>
                {
                    ["ok"] = ok, ["studying"] = a.StudiedConstellation is { } s2 ? S(s2.Constellation.Id) : null, ["started"] = a.IsStarted,
                    ["active"] = Active(g), ["stop_after_s"] = ok ? stopAfter : null,
                    ["message"] = ok ? null : "the game did not start studying it",
                };
            },
            Event = _ => ("write_start", "MelvorBase:Astrology", c.Constellation.Id, null),
        };
    }

    static Prepared Unlock(Game g, JsonElement args)
    {
        string? constellation = Arg(args, "constellation"), node = Arg(args, "node");
        if (constellation == null) return No(400, "args", "constellation is required");
        AstrologyActionComponent? a = Entity<AstrologyEntity>(g, "MelvorBase:Astrology")?.Action;
        if (a == null) return No(500, "missing", "astrology not found");
        ActiveAstrologyConstellation? c = a.ActiveConstellations.Values.FirstOrDefault(x => x.Constellation.Id == F(constellation));
        if (c == null) return No(404, "unknown_target", "no constellation " + constellation);
        AstrologyConstellation data = c.Constellation;
        int minorFree = Math.Max(0, c.AvailableMinorNodeCount - c.MinorNodeUnlockCount);
        int majorFree = Math.Max(0, c.AvailableMajorNodeCount - c.MajorNodeUnlockCount);
        var d = new Decision();
        d.Would["constellation"] = S(data.Id);
        d.Would["knowledge"] = Math.Floor(c.Knowledge);
        d.Would["minor"] = new List<object?> { c.MinorNodeUnlockCount, c.AvailableMinorNodeCount, data.MinorNodes.Count };
        d.Would["major"] = new List<object?> { c.MajorNodeUnlockCount, c.AvailableMajorNodeCount, data.MajorNodes.Count };

        var plan = new List<(AstrologyNode Node, bool Major)>();
        if (node != null)
        {
            AstrologyNode? n = data.MinorNodes.FirstOrDefault(x => x.Id == F(node));
            bool major = false;
            if (n == null) { n = data.MajorNodes.FirstOrDefault(x => x.Id == F(node)); major = n != null; }
            if (n == null) return No(d.Fail(404, "unknown_node", $"{node} is not a node of {S(data.Id)}; nodes: " + string.Join(", ", Known(data.MinorNodes.Concat(data.MajorNodes).Select(x => x.Id)))));
            if (major ? c.IsMajorNodeUnlocked(n) : c.IsMinorNodeUnlocked(n)) return No(d.Nothing("already unlocked"));
            if ((major ? majorFree : minorFree) <= 0) return No(d.Fail(422, "knowledge", $"no {(major ? "major" : "minor")} node is available yet"));
            if (!n.UnlockRequirements.AreMet) return No(d.Fail(422, "requirements", "the node's requirements are not met"));
            plan.Add((n, major));
        }
        else
        {
            plan.AddRange(data.MinorNodes.Where(n => !c.IsMinorNodeUnlocked(n) && n.UnlockRequirements.AreMet).Take(minorFree).Select(n => (n, false)));
            plan.AddRange(data.MajorNodes.Where(n => !c.IsMajorNodeUnlocked(n) && n.UnlockRequirements.AreMet).Take(majorFree).Select(n => (n, true)));
            plan = plan.Take(Rails.MaxNodesPerCall).ToList();
        }
        d.Would["nodes"] = plan.Select(p => (object?)new Dictionary<string, object?> { ["node"] = S(p.Node.Id), ["type"] = p.Major ? "major" : "minor" }).ToList();
        if (plan.Count == 0) return No(d.Nothing("nothing to unlock right now"));
        d.Pass($"{plan.Count} node(s) affordable by knowledge (cap {Rails.MaxNodesPerCall} per call)");
        return new Prepared
        {
            Decision = d,
            Apply = () =>
            {
                var unlocked = new List<object?>();
                var failed = new List<object?>();
                foreach (var (n, major) in plan)
                {
                    bool ok = major ? c.UnlockMajorNode(n) : c.UnlockMinorNode(n);
                    (ok ? unlocked : failed).Add(new Dictionary<string, object?> { ["node"] = S(n.Id), ["type"] = major ? "major" : "minor" });
                    if (!ok) break;   // the game said no: stop rather than guess about order
                }
                return new Dictionary<string, object?>
                {
                    ["ok"] = unlocked.Count > 0, ["unlocked"] = unlocked, ["failed"] = failed,
                    ["minor"] = new List<object?> { c.MinorNodeUnlockCount, c.AvailableMinorNodeCount, data.MinorNodes.Count },
                    ["major"] = new List<object?> { c.MajorNodeUnlockCount, c.AvailableMajorNodeCount, data.MajorNodes.Count },
                    ["message"] = unlocked.Count > 0 ? null : "the game unlocked nothing",
                };
            },
            Event = r => ("write_unlock", "MelvorBase:Astrology", data.Id, (r["unlocked"] as List<object?>)?.Count),
        };
    }

    // ---------------------------------------------------------------- start / stop
    sealed record Target(ActionComponent Comp, string Id, bool Found, IEnumerable<string> Known, bool RequirementsMet,
        bool Running, string? Blocked, Action Select, Func<bool> IsSelected, Func<bool> IsDoing, Action? Restore);

    static Prepared Start(Game g, JsonElement args)
    {
        Decision d = Rails.CheckSkill(Arg(args, "skill"));
        if (!d.Ok) return No(d);
        string skill = (string)d.Would["skill"]!;
        if (!Num(args, "stop_after", out double? stopAfter)) return No(d.Fail(400, "args", "stop_after must be a number of seconds"));
        Decision sa = Rails.CheckStopAfter(stopAfter);
        if (!sa.Ok) return No(sa);
        d.Checks.AddRange(sa.Checks);
        string? location = Arg(args, "location");
        string? target = Arg(args, "recipe") ?? Arg(args, "action") ?? Arg(args, "target");
        if (skill == "Astrology") return Study(g, target ?? location, stopAfter);
        if (target == null) return No(d.Fail(400, "args", "target (or recipe/action) id is required"));
        string id = F(target);

        Target? t = skill switch
        {
            "Woodcutting" => Woodcutting(g, id),
            "Mining" => Mining(g, id),
            "Fishing" => Fishing(g, id, location),
            "Smithing" => Craft(Entity<SmithingEntity>(g, "MelvorBase:Smithing")?.Action, id),
            "Crafting" => Craft(Entity<CraftingEntity>(g, "MelvorBase:Crafting")?.Action, id),
            "Fletching" => Craft(Entity<FletchingEntity>(g, "MelvorBase:Fletching")?.Action, id),
            "Runecrafting" => Craft(Entity<RunecraftingEntity>(g, "MelvorBase:Runecrafting")?.Action, id),
            "Beastcrafting" => Craft(Entity<BeastcraftingEntity>(g, "MelvorBase:Beastcrafting")?.Action, id),
            "Cooking" => Craft(Entity<CookingEntity>(g, "MelvorBase:Cooking")?.Action, id),
            "Firemaking" => Craft(Entity<FiremakingEntity>(g, "MelvorBase:Firemaking")?.Action, id),
            "Herblore" => Craft(Entity<HerbloreEntity>(g, "MelvorBase:Herblore")?.Action, id),
            "Agility" => Agility(g, id),
            "Hunting" => Hunting(g, id),
            _ => null,
        };
        if (t == null) return No(d.Fail(500, "missing", $"{skill} not found in this game build"));
        d.Would["target"] = S(id);
        d.Would["active_now"] = Active(g);
        if (!t.Found) return No(d.Fail(404, "unknown_target", $"no {skill} target {target}; known: " + string.Join(", ", Known(t.Known))));
        if (!t.RequirementsMet) return No(d.Fail(422, "requirements", "its requirements are not met"));
        if (t.Blocked != null) return No(d.Fail(422, "cannot_start", t.Blocked));
        d.Pass("target found, requirements met");
        if (t.Running) return No(d.Nothing("already running (selecting it again would stop it)"));
        return new Prepared
        {
            Decision = d,
            Apply = () =>
            {
                StopAfter.Cancel("a new action was started");
                var before = Active(g);
                t.Select();
                // Start only what the game actually selected: if it kept another target selected, starting would run that one.
                if (!t.Comp.IsStarted && t.IsSelected()) t.Comp.TryStart();
                bool ok = t.Comp.IsStarted && t.IsDoing();
                bool restored = false;
                if (!ok && t.Restore != null && !g.ActionManager.HasActiveAction)
                {
                    try { t.Restore(); restored = g.ActionManager.HasActiveAction; } catch (Exception e) { Log.Write("restore failed: " + e.Message); }
                }
                if (ok && stopAfter != null) StopAfter.Schedule(g, t.Comp, t.IsDoing, skill, id, stopAfter.Value);
                return new Dictionary<string, object?>
                {
                    ["ok"] = ok, ["skill"] = skill, ["target"] = S(id), ["started"] = t.Comp.IsStarted,
                    ["previous"] = before, ["active"] = Active(g), ["restored_previous"] = restored,
                    ["stop_after_s"] = ok ? stopAfter : null,
                    ["message"] = ok ? null : "the game did not start it" + (restored ? " (previous action restored)" : ""),
                };
            },
            Event = _ => ("write_start", "MelvorBase:" + skill, id, null),
        };
    }

    static Target? Woodcutting(Game g, string id)
    {
        WoodcuttingActionComponent? c = Entity<WoodcuttingEntity>(g, "MelvorBase:Woodcutting")?.Action;
        if (c == null) return null;
        WoodcuttingTree? tree = c.Trees.Values.FirstOrDefault(t => t.Recipe.Id == id);
        return new Target(c, id, tree != null, c.Trees.Keys.Select(k => k.Id), tree?.Recipe.Requirements.AreMet ?? false,
            tree != null && c.IsStarted && ReferenceEquals(c.CuttingTree, tree), null,
            () => c.SelectTree(tree!), () => ReferenceEquals(c.CuttingTree, tree), () => ReferenceEquals(c.CuttingTree, tree), null);
    }

    static Target? Mining(Game g, string id)
    {
        MiningActionComponent? c = Entity<MiningEntity>(g, "MelvorBase:Mining")?.Action;
        if (c == null) return null;
        MiningRock? rock = c.Rocks.Values.FirstOrDefault(r => r.Recipe.Id == id);
        return new Target(c, id, rock != null, c.Rocks.Keys.Select(k => k.Id), rock?.Recipe.Requirements.AreMet ?? false,
            rock != null && c.IsStarted && ReferenceEquals(c.CurrentRock, rock), null,
            () => c.SelectRock(rock!), () => ReferenceEquals(c.CurrentRock, rock), () => ReferenceEquals(c.CurrentRock, rock), null);
    }

    static Target? Fishing(Game g, string id, string? location)
    {
        FishingActionComponent? c = Entity<FishingEntity>(g, "MelvorBase:Fishing")?.Action;
        if (c == null) return null;
        ActiveFishingRecipe? r = c.Recipes.Values.FirstOrDefault(x => x.Recipe.Id == id);
        string? blocked = r != null && location != null && r.Location.Id != F(location) ? $"{S(id)} is fished at {S(r.Location.Id)}, not {location}" : null;
        ActiveFishingRecipe? previous = c.IsStarted ? c.CurrentRecipe : null;
        return new Target(c, id, r != null, c.Recipes.Keys.Select(k => k.Id), r?.Recipe.Requirements.AreMet ?? false,
            r != null && c.IsStarted && ReferenceEquals(c.CurrentRecipe, r), blocked,
            () =>
            {
                if (c.IsStarted) c.TryStop(true);   // switching spots inside a running Fishing action: stop it first
                c.SetCurrentLocation(r!.ActiveLocation);
                c.SelectRecipe(r);
            },
            () => ReferenceEquals(c.CurrentRecipe, r) || ReferenceEquals(c.CurrentLocation?.SelectedRecipe, r),
            () => ReferenceEquals(c.CurrentRecipe, r),
            previous == null ? null : () => { c.SetCurrentLocation(previous.ActiveLocation); c.SelectRecipe(previous); if (!c.IsStarted) c.TryStart(); });
    }

    static Target? Craft<TRecipe, TActive>(CraftingActionComponent<TRecipe, TActive>? c, string id)
        where TRecipe : NamespacedObject, ICraftingRecipe, INamespacedDataClass<TRecipe>
        where TActive : class, IActiveCraftingRecipe
    {
        if (c == null) return null;
        TActive? r = c.ActiveRecipes.FirstOrDefault(kv => kv.Key.Id == id).Value;
        TRecipe? data = c.ActiveRecipes.Keys.FirstOrDefault(k => k.Id == id);
        string? blocked = r != null && !c.CanCreateRecipe(r) ? "missing materials for it" : null;
        TActive? previous = c.IsStarted ? c.SelectedRecipe : null;
        return new Target(c, id, r != null, c.ActiveRecipes.Keys.Select(k => k.Id), data?.Requirements.AreMet ?? false,
            r != null && c.IsStarted && (ReferenceEquals(c.CreatingRecipe, r) || ReferenceEquals(c.SelectedRecipe, r)), blocked,
            () =>
            {
                if (c.IsStarted) c.TryStop(true);   // switching recipes inside a running action: stop it first
                c.SelectRecipe(r!);
            },
            () => ReferenceEquals(c.SelectedRecipe, r),
            () => ReferenceEquals(c.SelectedRecipe, r) || ReferenceEquals(c.CreatingRecipe, r),
            previous == null ? null : () => { c.SelectRecipe(previous); if (!c.IsStarted) c.TryStart(); });
    }

    static Target? Agility(Game g, string id)
    {
        AgilityActionComponent? c = Entity<AgilityEntity>(g, "MelvorBase:Agility")?.Action;
        if (c == null) return null;
        ActiveAgilityCourse? course = c.Courses.Values.FirstOrDefault(x => x.Course.Id == id);
        return new Target(c, id, course != null, c.Courses.Keys.Select(k => k.Id), course?.Course.Requirements.AreMet ?? false,
            course != null && c.IsStarted && ReferenceEquals(c.CurrentCourse, course), null,
            () => c.SelectCourse(course!), () => ReferenceEquals(c.CurrentCourse, course), () => ReferenceEquals(c.CurrentCourse, course), null);
    }

    static Target? Hunting(Game g, string id)
    {
        HuntingActionComponent? c = Entity<HuntingEntity>(g, "MelvorBase:Hunting")?.Action;
        if (c == null) return null;
        ActiveHuntingAnimal? animal = c.Animals.Values.FirstOrDefault(x => x.Animal.Id == id);
        string? blocked = null;
        if (animal != null)
        {
            bool trapReady = animal.TraplessEnabled || (animal.SelectedTrap is { } trap && Bank(g).Inventory.GetQuantity(trap) > 0);
            if (!trapReady) blocked = "no usable trap chosen for it: choose one in the game first (the bridge does not pick traps)";
            else if (!c.CanTrackAnimal(animal)) blocked = "the game says it cannot be tracked now";
        }
        return new Target(c, id, animal != null, c.Animals.Keys.Select(k => k.Id), animal?.Animal.Requirements.AreMet ?? false,
            animal != null && c.IsStarted && ReferenceEquals(c.CurrentAnimal, animal), blocked,
            () =>
            {
                c.SelectLocation(animal!.Location);
                c.SelectAnimal(animal);
                if (!ReferenceEquals(c.SelectedAnimal, animal)) return;
                // StartTracking on the animal already current would toggle it off.
                if (!ReferenceEquals(c.CurrentAnimal, animal)) c.StartTracking();
            },
            () => ReferenceEquals(c.CurrentAnimal, animal), () => ReferenceEquals(c.CurrentAnimal, animal), null);
    }

    static Prepared Stop(Game g, JsonElement args)
    {
        bool force = false;
        if (args.TryGetProperty("force", out var f))
        {
            if (f.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return No(400, "args", "force must be true or false");
            force = f.GetBoolean();
        }
        var d = new Decision();
        d.Would["active_now"] = Active(g);
        d.Would["force"] = force;
        if (!g.ActionManager.HasActiveAction) return No(d.Nothing("nothing is running"));
        d.Pass("an action is running; stopping leaves the game idle until something else starts");
        return new Prepared
        {
            Decision = d,
            Apply = () =>
            {
                StopAfter.Cancel("stopped by /skill/stop");
                bool r = g.ActionManager.TryStopActive(force);
                bool queued = g.ActionManager.ActiveActions.Any(a => a.QueueStop);
                return new Dictionary<string, object?>
                {
                    ["ok"] = r || queued || !g.ActionManager.HasActiveAction, ["stopped"] = !g.ActionManager.HasActiveAction,
                    ["stops_after_this_cycle"] = queued, ["active"] = Active(g),
                };
            },
            Event = _ => ("write_stop", null, null, null),
        };
    }

    // ---------------------------------------------------------------- shop
    static Prepared Buy(Game g, JsonElement args)
    {
        string? pid = Arg(args, "purchase_id");
        if (pid == null) return No(400, "args", "purchase_id is required");
        if (!WholeNum(args, "qty", out long? qtyArg) || !WholeNum(args, "max_gold", out long? maxGold)) return No(400, "args", "qty and max_gold must be whole numbers");
        int qty = (int)Math.Clamp(qtyArg ?? 1, -1, 1_000_000);
        ShopComponent? shop = Entity<ShopEntity>(g, "MelvorBase:Shop")?.Shop;
        if (shop == null) return No(500, "missing", "shop not found");
        ShopPurchase? p = shop.Purchases.FirstOrDefault(x => x.Id == F(pid));
        if (p == null) return No(404, "unknown_purchase", $"no shop purchase {pid}");

        long goldCost = 0;
        var other = new List<(string, long)>();
        foreach (var cq in p.Costs.Currencies)
        {
            if (cq.Currency.Id == "MelvorBase:GoldPieces") goldCost += cq.Quantity;
            else other.Add((cq.Currency.Id, cq.Quantity));
        }
        var items = p.Costs.Items.Select(iq => new Rails.ItemCost(iq.Item.Id, iq.Quantity, Bank(g).Inventory.GetQuantity(iq.Item))).ToList();
        var gear = p.Provides.Items.Where(iq => IsGear(iq.Item) || iq.Item.Capabilities.Contains<FoodCapability>()).Select(iq => iq.Item.Id).ToList();
        int capped = qty >= 1 ? shop.CapPurchaseQuantity(p, qty) : 0;
        var facts = new Rails.ShopFacts(p.Id, p.Category?.Id ?? "", p.Subcategory?.Id ?? "", p.IsUpgrade, shop.IsPurchased(p),
            p.Requirements.AreMet, goldCost, other, items, gear, Gold(g), capped);
        Decision d = Rails.CheckShop(facts, qty, maxGold, BridgeConfig.Current);
        if (!d.Ok || d.NoOp) return No(d);
        long cap = Math.Min(maxGold!.Value, BridgeConfig.Current.ShopMaxGoldPerCall);
        return new Prepared
        {
            Decision = d,
            Apply = () =>
            {
                long before = Gold(g);
                InventoryWalletTransactionResult r = shop.ProcessPurchase(p, qty);
                long after = Gold(g);
                if (before - after > cap) Log.Write($"WARNING: purchase {p.Id} spent {before - after} gp, over the cap {cap}");
                return new Dictionary<string, object?>
                {
                    ["ok"] = r == InventoryWalletTransactionResult.Success, ["result"] = r.ToString(), ["purchase"] = S(p.Id), ["qty"] = qty,
                    ["gold_before"] = before, ["gold_after"] = after, ["gold_spent"] = before - after,
                    ["message"] = r == InventoryWalletTransactionResult.Success ? null : "the game refused: " + r,
                };
            },
            Event = r => ("write_purchase", null, p.Id, qty),
        };
    }

    // ---------------------------------------------------------------- bank sell
    static Prepared Sell(Game g, JsonElement args)
    {
        string? itemId = Arg(args, "item");
        if (itemId == null) return No(400, "args", "item is required");
        if (!WholeNum(args, "qty", out long? qty) || qty == null) return No(400, "args", "qty is required (whole number)");
        if (!WholeNum(args, "keep", out long? keep)) return No(400, "args", "keep must be a whole number");
        var inv = Bank(g).Inventory;
        bool exists = inv.ItemRegistry.TryGetObjectById(F(itemId), out Item? it) && it != null;
        long held = exists ? inv.GetQuantity(it!) : 0;
        long price = exists && it!.SellsFor is { } sf && sf.Currency.Id == "MelvorBase:GoldPieces" ? sf.Quantity : 0;
        var facts = new Rails.SellFacts(F(itemId), exists, exists && IsGear(it!), exists && inv.Stacks.Any(st => ReferenceEquals(st.Item, it) && st.IsLocked), held, price);
        Decision d = Rails.CheckSell(facts, qty.Value, keep ?? 0, BridgeConfig.Current);
        if (!d.Ok || d.NoOp) return No(d);
        int n = (int)qty.Value;
        return new Prepared
        {
            Decision = d,
            Apply = () =>
            {
                long before = Gold(g), heldBefore = inv.GetQuantity(it!);
                var stats = Bank(g).ItemSales.GetItemStats(it!);
                try { Bank(g).ItemSales.SellItem(it!, stats, n); }
                finally { stats.Destroy(); }
                long after = Gold(g), heldAfter = inv.GetQuantity(it!);
                bool ok = heldAfter == heldBefore - n;
                return new Dictionary<string, object?>
                {
                    ["ok"] = ok, ["item"] = S(it!.Id), ["qty"] = n, ["held_before"] = heldBefore, ["held_after"] = heldAfter,
                    ["gold_before"] = before, ["gold_after"] = after, ["gold_gained"] = after - before,
                    ["message"] = ok ? null : "the game sold a different amount; check /state",
                };
            },
            Event = _ => ("write_sell", null, it!.Id, n),
        };
    }
}

/// <summary>
/// The one pending "stop_after" from /skill/start or a study. Checked every unpaused frame. When due, it stops the
/// action only if that same action is still running the same target, and only if the kill switch is off and the
/// version gate open; otherwise it is dropped. Any new start/stop or a character change cancels it. Audited.
/// </summary>
public static class StopAfter
{
    sealed record Pending(Game Game, ActionComponent Comp, Func<bool> IsDoing, string Skill, string Target, DateTime DueUtc);
    static Pending? s_pending;
    internal static Audit? Audit { get; set; }

    public static object? Describe() => s_pending is { } p
        ? new Dictionary<string, object?> { ["skill"] = p.Skill, ["target"] = Rails.Short(p.Target), ["due_in_s"] = Math.Max(0, (int)(p.DueUtc - DateTime.UtcNow).TotalSeconds) }
        : null;

    internal static void Schedule(Game g, ActionComponent comp, Func<bool> isDoing, string skill, string target, double seconds)
        => s_pending = new Pending(g, comp, isDoing, skill, target, DateTime.UtcNow.AddSeconds(seconds));

    internal static void Cancel(string why)
    {
        if (s_pending is not { } p) return;
        s_pending = null;
        Record(p, "stop_after_cancelled", 200, why);
    }

    public static bool HasPending => s_pending != null;

    /// <summary>Main thread, unpaused frames only.</summary>
    public static void Tick(Func<Game?> current, Func<bool> killSwitchEngaged, Func<bool> gateOk)
    {
        if (s_pending is not { } p) return;
        if (DateTime.UtcNow < p.DueUtc) return;
        if (!ReferenceEquals(current(), p.Game)) { Cancel("character changed"); return; }
        s_pending = null;
        bool killSwitch = killSwitchEngaged();
        if (killSwitch || !gateOk()) { Record(p, "stop_after_cancelled", 423, killSwitch ? "kill switch engaged" : "version gate closed"); return; }
        if (!p.Comp.IsStarted || !p.IsDoing()) { Record(p, "stop_after_skipped", 200, "that action is no longer the one running"); return; }
        bool stopped;
        try { stopped = p.Game.ActionManager.TryStopActive(false); }
        catch (Exception e) { Record(p, "stop_after_failed", 500, e.Message); return; }
        Record(p, "stop_after", 200, stopped ? "stopped" : "stop requested (ends after this cycle)");
        EventFeed.Record("write_stop", "MelvorBase:" + p.Skill, p.Target, null);
    }

    static void Record(Pending p, string phase, int code, string message)
    {
        var a = Audit;
        a?.Append(a.NextId(), phase, "/skill/start#stop_after", null, false, code, w =>
        {
            w.WriteString("skill", p.Skill);
            w.WriteString("target", Rails.Short(p.Target));
            w.WriteString("message", message);
        });
    }
}
