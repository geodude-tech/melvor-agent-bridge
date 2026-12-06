using System;
using System.Collections.Generic;
using System.Text.Json;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.Experience;
using GamesByMalcs.Melvor2.Core;
using GamesByMalcs.Melvor2.Entities;
using GamesByMalcs.Melvor2.Entities.Astrology;

namespace MelvorAgentBridge;

/// <summary>
/// A ring buffer of game events (action started/stopped, level up, astrology unlocks, studied constellation
/// changed), filled by handlers on the game's own events. Handlers run on whatever thread the game raises them
/// on (the offline-progress thread too), so they only record ids under a lock and never throw into the game.
/// </summary>
public static class EventFeed
{
    const int Capacity = 512;
    sealed record Entry(long Seq, long AtMs, string Type, string? Skill, string? Target, int? Level);
    static readonly Entry?[] Ring = new Entry?[Capacity];
    static readonly object Gate = new();
    static long s_next = 1;
    static Game? s_attached;
    static readonly List<Action> s_detach = new();

    public static long NextSeq { get { lock (Gate) return s_next; } }

    static void Add(string type, string? skill, string? target = null, int? level = null)
    {
        try
        {
            lock (Gate)
            {
                long seq = s_next++;
                Ring[seq % Capacity] = new Entry(seq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), type, Short(skill), Short(target), level);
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
            EventHandler<ActionStoppedEventArgs> stopped = (_, e) => { try { Add("action_stopped", e.Action.Entity.Id, e.Action.CurrentDescription?.Id); } catch { } };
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
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
        }
        return buf.ToArray();
    }
}
