using System;
using System.Collections.Generic;
using System.Text.Json;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.Experience;
using GamesByMalcs.Melvor2.Core;
using GamesByMalcs.Melvor2.Entities;
using GamesByMalcs.Melvor2.Entities.Astrology;
using GamesByMalcs.Melvor2.Entities.Shop;
using GamesByMalcs.Melvor2.Components.Shop;
using GamesByMalcs.Melvor2.Components.ItemSales;

namespace MelvorAgentBridge;

/// <summary>
/// A ring buffer of game events (action started/stopped, level up, astrology unlocks, studied constellation
/// changed, shop purchases, item sales, and the bridge's own applied writes), filled by handlers on the game's own events. Handlers run on whatever thread the game raises them
/// on (the offline-progress thread too), so they only record ids under a lock and never throw into the game.
/// action_stopped carries reason: out_of_inputs, user_stopped, or unknown.
/// </summary>
public static class EventFeed
{
    const int Capacity = 512;
    sealed record Entry(long Seq, long AtMs, string Type, string? Skill, string? Target, int? Level, long? Qty, string? Reason);
    static readonly Entry?[] Ring = new Entry?[Capacity];
    static readonly object Gate = new();
    static long s_next = 1;
    static Game? s_attached;
    static readonly List<Action> s_detach = new();
    static volatile bool s_bridgeStop;

    public static long NextSeq { get { lock (Gate) return s_next; } }

    /// <summary>Any thread. Used by the write path for bridge-made changes ("write_*" events).</summary>
    internal static void Record(string type, string? skill, string? target, long? qty)
    {
        if (type == "write_stop") s_bridgeStop = true;
        Add(type, skill, target, null, qty);
    }

    static void Add(string type, string? skill, string? target = null, int? level = null, long? qty = null, string? reason = null)
    {
        try
        {
            lock (Gate)
            {
                long seq = s_next++;
                Ring[seq % Capacity] = new Entry(seq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), type, Short(skill), Short(target), level, qty, reason);
            }
        }
        catch { }
    }

    internal static string? Short(string? id) => id != null && id.StartsWith("MelvorBase:") ? id[11..] : id;

    public static bool IsAttachedTo(Game? g) => ReferenceEquals(g, s_attached);

    /// <summary>Main thread. Detaches from the previous character, attaches to this one (or none).</summary>
    public static void Attach(Game? g)
    {
        foreach (Action d in s_detach) { try { d(); } catch { } }
        s_detach.Clear();
        s_attached = g;
        if (g == null) return;
        Add("character_opened", null);

        try
        {
            EventHandler<ActionStartedEventArgs> started = (_, e) => { try { Add("action_started", e.Action.Entity.Id, e.Action.CurrentDescription?.Id); } catch { } };
            EventHandler<ActionStoppedEventArgs> stopped = (_, e) =>
            {
                try
                {
                    bool bridge = s_bridgeStop;
                    s_bridgeStop = false;
                    bool? afford = s_attached != null ? RunoutReader.CanAffordNextCraft(s_attached, e.Action) : null;
                    string reason = RunoutMath.StopReason(afford, e.Action.QueueStop, bridge);
                    Add("action_stopped", e.Action.Entity.Id, e.Action.CurrentDescription?.Id, reason: reason);
                }
                catch { }
            };
            g.ActionManager.ActionStarted += started;
            g.ActionManager.ActionStopped += stopped;
            s_detach.Add(() => { g.ActionManager.ActionStarted -= started; g.ActionManager.ActionStopped -= stopped; });
        }
        catch (Exception e) { Log.Write("events: action hooks unavailable: " + e.Message); }

        try
        {
            foreach (ILeveledEntity<ExperienceComponent> skill in g.LeveledEntities)
            {
                string id = skill.Id;
                ExperienceComponent xp = skill.Experience;
                EventHandler<ValueChangedEventArgs<int>> h = (_, e) => { try { if (e.NewValue > e.OldValue) Add("level_up", id, null, e.NewValue); } catch { } };
                xp.LevelChanged += h;
                s_detach.Add(() => xp.LevelChanged -= h);
            }
        }
        catch (Exception e) { Log.Write("events: level hooks unavailable: " + e.Message); }

        try
        {
            if (g.Entities.TryGetObjectById("MelvorBase:Astrology", out GameEntity? ent) && ent is AstrologyEntity astro)
            {
                AstrologyActionComponent a = astro.Action;
                EventHandler<ValueChangedEventArgs<ActiveAstrologyConstellation?>> studied = (_, e) => { try { Add("astrology_studying", "MelvorBase:Astrology", e.NewValue?.Constellation.Id); } catch { } };
                a.StudiedConstellationChanged += studied;
                s_detach.Add(() => a.StudiedConstellationChanged -= studied);
                foreach (ActiveAstrologyConstellation c in a.ActiveConstellations.Values)
                {
                    EventHandler<NodeUnlockedEventArgs> minor = (_, e) => { try { Add("astrology_minor_unlocked", e.Constellation.Id, e.Node.Id); } catch { } };
                    EventHandler<NodeUnlockedEventArgs> major = (_, e) => { try { Add("astrology_major_unlocked", e.Constellation.Id, e.Node.Id); } catch { } };
                    c.MinorNodeUnlocked += minor;
                    c.MajorNodeUnlocked += major;
                    s_detach.Add(() => { c.MinorNodeUnlocked -= minor; c.MajorNodeUnlocked -= major; });
                }
            }
        }
        catch (Exception e) { Log.Write("events: astrology hooks unavailable: " + e.Message); }

        try
        {
            if (g.Entities.TryGetObjectById("MelvorBase:Shop", out GameEntity? se) && se is ShopEntity shop)
            {
                ShopComponent sc = shop.Shop;
                EventHandler<ShopPurchaseBoughtEventArgs> bought = (_, e) => { try { Add("purchase", null, e.Purchase.Id, null, e.NewValue - e.OldValue); } catch { } };
                sc.PurchaseBought += bought;
                s_detach.Add(() => sc.PurchaseBought -= bought);
            }
            if (g.Entities.TryGetObjectById("MelvorBase:Bank", out GameEntity? bke) && bke is GamesByMalcs.Melvor2.Entities.Bank.BankEntity bank)
            {
            ItemSaleComponent sales = bank.ItemSales;
            EventHandler<ItemSoldEventArgs> sold = (_, e) => { try { Add("item_sold", null, e.Item.Id, null, e.Quantity); } catch { } };
            sales.ItemSold += sold;
            s_detach.Add(() => sales.ItemSold -= sold);
            }
        }
        catch (Exception e) { Log.Write("events: shop/sale hooks unavailable: " + e.Message); }
    }

    /// <summary>Any thread. Events with seq &gt;= since (oldest kept first), and the cursor for the next call.</summary>
    public static byte[] Since(long since, int max)
    {
        var buf = new System.IO.MemoryStream();
        using (var w = new Utf8JsonWriter(buf))
        {
            lock (Gate)
            {
                long first = Math.Max(Math.Max(since, s_next - Capacity), 1);
                w.WriteStartObject();
                w.WriteBoolean("ok", true);
                w.WriteNumber("next", Math.Min(s_next, first + max));
                w.WriteBoolean("truncated", since > 0 && since < s_next - Capacity);
                w.WriteStartArray("events");
                for (long s = first; s < s_next && s < first + max; s++)
                {
                    Entry? e = Ring[s % Capacity];
                    if (e == null || e.Seq != s) continue;
                    w.WriteStartObject();
                    w.WriteNumber("seq", e.Seq);
                    w.WriteNumber("at", e.AtMs);
                    w.WriteString("type", e.Type);
                    if (e.Skill != null) w.WriteString("skill", e.Skill);
                    if (e.Target != null) w.WriteString("target", e.Target);
                    if (e.Level != null) w.WriteNumber("level", e.Level.Value);
                    if (e.Qty != null) w.WriteNumber("qty", e.Qty.Value);
                    if (e.Reason != null) w.WriteString("reason", e.Reason);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
        }
        return buf.ToArray();
    }
}
