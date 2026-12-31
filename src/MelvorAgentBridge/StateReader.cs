using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.CurrencyWallets;
using GamesByMalcs.Melvor2.Components.Experience;
using GamesByMalcs.Melvor2.Components.Inventories;
using GamesByMalcs.Melvor2.Core;
using GamesByMalcs.Melvor2.Entities;
using GamesByMalcs.Melvor2.Entities.Astrology;
using GamesByMalcs.Melvor2.Entities.Bank;

namespace MelvorAgentBridge;

/// <summary>
/// Builds /state JSON from the live game. Main thread only (called through FramePump). Read-only: it calls
/// getters and nothing else. Ids drop the "MelvorBase:" prefix to keep the summary small.
/// Summary (default): active actions with cycle time left and runout, gold, bank used/max, configured key item counts,
/// every skill [level, xp], and the studied constellation's node counts.
/// ?fields= adds detail: bank (every stack), astrology (every constellation), currencies, all.
/// </summary>
public static class StateReader
{
    public static readonly string[] KnownFields = { "summary", "bank", "astrology", "currencies", "all" };

    static string S(string id) => EventFeed.Short(id)!;

    public static byte[] Build(Game g, HashSet<string> fields)
    {
        bool all = fields.Contains("all");
        var buf = new MemoryStream();
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            w.WriteBoolean("ok", true);
            w.WriteNumber("at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            w.WriteString("game_version", BridgeHost.GameVersion);
            w.WriteNumber("state_schema", BridgeHost.StateSchema);
            w.WriteNumber("events_next", EventFeed.NextSeq);

            Section(w, "active", v => Active(v, g));
            BankEntity? bank = g.Entities.TryGetObjectById("MelvorBase:Bank", out GameEntity? be) ? be as BankEntity : null;
            if (bank != null)
            {
                Section(w, "gold", v => v.WriteNumberValue(Currency(bank, "MelvorBase:GoldPieces")));
                Section(w, "bank", v =>
                {
                    v.WriteStartObject();
                    v.WriteNumber("used", bank.Inventory.StackCount);
                    v.WriteNumber("max", bank.Inventory.MaxStacks);
                    v.WriteEndObject();
                });
                if (BridgeConfig.Current.KeyItems.Count > 0)
                    Section(w, "key_items", v =>
                    {
                        v.WriteStartObject();
                        foreach (string id in new HashSet<string>(BridgeConfig.Current.KeyItems)) v.WriteNumber(S(id), Count(bank, id));
                        v.WriteEndObject();
                    });
                if (all || fields.Contains("bank")) Section(w, "bank_items", v => BankItems(v, bank));
                if (all || fields.Contains("currencies")) Section(w, "currencies", v => Currencies(v, bank));
            }
            Section(w, "skills", v =>
            {
                v.WriteStartObject();
                foreach (ILeveledEntity<ExperienceComponent> s in g.LeveledEntities)
                {
                    v.WriteStartArray(S(s.Id));
                    v.WriteNumberValue(s.Experience.Level);
                    v.WriteNumberValue(Math.Floor(s.Experience.Xp));
                    v.WriteEndArray();
                }
                v.WriteEndObject();
            });
            if (g.Entities.TryGetObjectById("MelvorBase:Astrology", out GameEntity? ae) && ae is AstrologyEntity astro)
                Section(w, "astrology", v => Astrology(v, astro, all || fields.Contains("astrology")));
            w.WriteEndObject();
        }
        return buf.ToArray();
    }

    // Each section is written into its own buffer first, so one failing section (for example a renamed member
    // after a game update) leaves valid JSON with "<name>_error" instead of losing the whole answer.
    static void Section(Utf8JsonWriter w, string name, Action<Utf8JsonWriter> writeValue)
    {
        byte[] bytes;
        try
        {
            var ms = new MemoryStream();
            using (var inner = new Utf8JsonWriter(ms)) writeValue(inner);
            bytes = ms.ToArray();
        }
        catch (Exception e) { w.WriteString(name + "_error", e.GetType().Name + ": " + e.Message); return; }
        w.WritePropertyName(name);
        w.WriteRawValue(bytes, skipInputValidation: true);
    }

    static void Active(Utf8JsonWriter w, Game g)
    {
        w.WriteStartArray();
        foreach (ActionComponent a in g.ActionManager.ActiveActions)
        {
            w.WriteStartObject();
            w.WriteString("skill", S(a.Entity.Id));
            if (a.CurrentDescription is { } d) w.WriteString("target", S(d.Id));
            w.WriteBoolean("started", a.IsStarted);
            if (!a.IsTimerIndeterminate && a.ActionTimer is { } t && Constants.TicksPerSecond > 0)
            {
                w.WriteNumber("cycle_s", Math.Round((double)t.WaitTicks / Constants.TicksPerSecond, 2));
                w.WriteNumber("cycle_s_left", Math.Round((double)t.TicksLeft / Constants.TicksPerSecond, 2));
            }
            WriteRunout(w, g, a);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    static void WriteRunout(Utf8JsonWriter w, Game g, ActionComponent a)
    {
        w.WritePropertyName("runout");
        RunoutSnapshot? r = RunoutReader.For(g, a);
        if (r == null) { w.WriteNullValue(); return; }
        w.WriteStartObject();
        w.WriteNumber("crafts_left", r.CraftsLeft);
        if (r.LimitingInput != null) w.WriteString("limiting_input", r.LimitingInput);
        else w.WriteNull("limiting_input");
        w.WriteStartArray("inputs");
        foreach (RunoutCost i in r.Inputs)
        {
            w.WriteStartObject();
            w.WriteString("id", i.Id);
            w.WriteNumber("have", i.Have);
            w.WriteNumber("per_craft", i.PerCraft);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        if (r.EtaS is { } eta) w.WriteNumber("eta_s", eta);
        else w.WriteNull("eta_s");
        w.WriteEndObject();
    }

    static long Currency(BankEntity bank, string id)
    {
        foreach (KeyValuePair<GamesByMalcs.Melvor2.Data.Currencies.Currency, IReadOnlyCurrencyStack> kv in bank.Wallet.Stacks)
            if (kv.Key.Id == id) return kv.Value.Quantity;
        return 0;
    }

    static void Currencies(Utf8JsonWriter w, BankEntity bank)
    {
        w.WriteStartObject();
        foreach (var kv in bank.Wallet.Stacks) w.WriteNumber(S(kv.Key.Id), kv.Value.Quantity);
        w.WriteEndObject();
    }

    static long Count(BankEntity bank, string id)
    {
        long n = 0;
        foreach (IReadonlyItemStack s in bank.Inventory.Stacks) if (s.Item.Id == id) n += s.Quantity;
        return n;
    }

    static void BankItems(Utf8JsonWriter w, BankEntity bank)
    {
        w.WriteStartObject();
        var seen = new Dictionary<string, long>();
        foreach (IReadonlyItemStack s in bank.Inventory.Stacks)
        {
            if (s.IsPlaceholder) continue;
            string id = S(s.Item.Id);
            seen[id] = seen.TryGetValue(id, out long n) ? n + s.Quantity : s.Quantity;
        }
        foreach (var kv in seen.OrderBy(k => k.Key, StringComparer.Ordinal)) w.WriteNumber(kv.Key, kv.Value);
        w.WriteEndObject();
    }

    static void Astrology(Utf8JsonWriter w, AstrologyEntity astro, bool detail)
    {
        AstrologyActionComponent a = astro.Action;
        w.WriteStartObject();
        if (a.StudiedConstellation is { } st)
        {
            w.WriteString("studying", S(st.Constellation.Id));
            Counts(w, st);
        }
        if (detail)
        {
            w.WriteStartObject("constellations");
            foreach (ActiveAstrologyConstellation c in a.ActiveConstellations.Values)
            {
                w.WriteStartObject(S(c.Constellation.Id));
                Counts(w, c);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    // minor/major = [unlocked, available (earned by knowledge), total]
    static void Counts(Utf8JsonWriter w, ActiveAstrologyConstellation c)
    {
        w.WriteNumber("knowledge", Math.Floor(c.Knowledge));
        w.WriteStartArray("minor");
        w.WriteNumberValue(c.MinorNodeUnlockCount); w.WriteNumberValue(c.AvailableMinorNodeCount); w.WriteNumberValue(c.Constellation.MinorNodes.Count);
        w.WriteEndArray();
        w.WriteStartArray("major");
        w.WriteNumberValue(c.MajorNodeUnlockCount); w.WriteNumberValue(c.AvailableMajorNodeCount); w.WriteNumberValue(c.Constellation.MajorNodes.Count);
        w.WriteEndArray();
        var need = c.Constellation.MinorNodeUnlockKnowledge;
        if (c.AvailableMinorNodeCount < need.Count) w.WriteNumber("next_knowledge", need[c.AvailableMinorNodeCount]);
    }
}
