using System;
using System.Collections.Generic;
using UnityEngine;
using WrathAccess.Events.Grouping;
using WrathAccess.Exploration.Overlays;

namespace WrathAccess.Events
{
    // The grouped actions (weapon attacks, full attacks, what a spell did, a lasting effect's tick,
    // and the deaths they cause): collected by the grouper, emitted here once complete.
    internal static partial class EventDispatcher
    {
        /// <summary>Fed directly by <see cref="CombatSource"/>, in the order the game reports things.</summary>
        internal static readonly ActionGrouper<ModEvent> Actions = new ActionGrouper<ModEvent>();

        private static readonly List<ActionGroup<ModEvent>> _closed = new List<ActionGroup<ModEvent>>();
        private static readonly string[] CreatureBuckets = { "party", "enemy", "neutral" };

        private static void TickActions()
        {
            // Real time must keep up, so a spell's results are held about a second at most; in
            // turn-based the game waits for us, so wait for the spell to finish.
            int state = EventSettings.CurrentState();
            Actions.CastHold = state == 2 ? 6f : 1f;
            bool paused = false;
            try { paused = Kingmaker.Game.Instance != null && Kingmaker.Game.Instance.IsPaused; } catch { }

            _closed.Clear();
            Actions.Tick(Time.realtimeSinceStartup, paused, _closed);
            for (int i = 0; i < _closed.Count; i++)
            {
                try { EmitAction(_closed[i], state); }
                catch (Exception ex) { Main.Log?.Error("[events] action failed: " + ex); }
            }
            _closed.Clear();
        }

        // Casts announced at the moment they took effect, by the cast they announce.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, CastFact> _announced
            = new System.Runtime.CompilerServices.ConditionalWeakTable<object, CastFact>();

        /// <summary>A cast is being announced as it takes effect, so its result follows at once.</summary>
        internal static void CastAnnounced(object cast, CastFact fact)
        {
            if (cast == null) return;
            _announced.Remove(cast);
            _announced.Add(cast, fact);
        }

        // "Seelah uses Smite Evil on Schir" was just spoken, and all that came of it is that Schir has
        // Smite Evil: the result has nothing to add. Anything more (a save, a second creature, damage)
        // does, and so does the result of a cast announced when it BEGAN: that it landed is news.
        private static bool SaidByCast(ActionGroup<ModEvent> group, List<ActionFact> facts)
        {
            if (group.Kind != ActionKind.Cast || group.Key == null || group.Lives.Count > 0) return false;
            if (!_announced.TryGetValue(group.Key, out var cast) || !cast.Spoken) return false;
            foreach (var f in facts)
                if (!(f is EffectFact e) || e.Kind != EffectKind.Gained || e.What != e.Label || !cast.Tells(e.Target)) return false;
            return true;
        }

        // An attack is named by its blows, whatever else they caused (even a miss with a consequence).
        private static ActionFact Lead(List<ActionFact> facts, bool attacks)
        {
            if (attacks)
            {
                var blows = facts.FindAll(f => f is DamageFact);
                if (blows.Count > 0) facts = blows;
            }
            var lead = facts[0];
            foreach (var f in facts) if (f.Rank < lead.Rank) lead = f;
            return lead;
        }

        private static void EmitAction(ActionGroup<ModEvent> group, int state)
        {
            if (!Main.Enabled) return;
            var system = EventsSystem.Current;
            var tree = system?.Tree;
            string off = system == null ? "no_settings" : !system.On ? "events_off" : null;

            // Lives the damage lines have spoken for; the rest are spoken on their own.
            var told = new HashSet<ModEvent>();

            if (group.Facts.Count > 0)
            {
                foreach (var bucket in CreatureBuckets)
                {
                    // What the player cannot perceive never enters the pipeline, the history included.
                    var all = new List<ActionFact>();
                    foreach (var f in group.Facts)
                    {
                        var d = f as ActionFact;
                        if (d != null && d.Type != null && EventTypes.Bucket(d.Type, d.Source) == bucket && d.Visible) all.Add(d);
                    }
                    if (all.Count == 0) continue;

                    // A line can hold several kinds of thing (damage, saves, conditions), each with its
                    // own switch and distance: what is turned off is left out, and the weightiest of
                    // what remains lends the line its voice and detail. The attempts of one full attack
                    // go together instead: "hits 2 of 3 times" needs its miss. What they caused does not.
                    bool attacks = group.Kind == ActionKind.Swing || group.Kind == ActionKind.FullAttack;
                    var near = new List<ActionFact>();
                    bool anyOn = false;
                    var whole = Lead(all, attacks).Type;
                    foreach (var d in all)
                    {
                        var own = EventSettings.Resolve(tree, attacks && d is DamageFact ? whole : d.Type, bucket, state);
                        if (!own.Announce) continue;
                        anyOn = true;
                        if (InRange(d, own.MaxDistanceFeet)) near.Add(d);
                    }

                    string why = off ?? (!anyOn ? "turned_off" : near.Count == 0 ? "too_far" : null);
                    var spoken = why == null ? near : all;
                    var type = Lead(spoken, attacks).Type;
                    var policy = EventSettings.Resolve(tree, type, bucket, state);
                    var detail = EventSettings.Detail(tree, type, bucket, state);
                    var lives = new List<LifeFact>();
                    foreach (var l in group.Lives)
                    {
                        var life = l as LifeFact;
                        if (life == null) continue;
                        foreach (var d in spoken) if (ReferenceEquals(d.Target, life.Unit)) { lives.Add(life); break; }
                    }

                    string line = ActionRenderer.Render(group.Kind, group.AfterEach, spoken, lives, detail, bucket);
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    if (why == null && policy.Priority == EventPriority.Ambient && Busy()) why = "busy";
                    if (why == null && SaidByCast(group, spoken)) why = "cast_line";

                    // The history has all of it, what was left out of the line included.
                    var node = HistorySteps.Of(line, all, group.Lives);
                    if (why != null)
                    {
                        EventHistory.Add(type, bucket, node, false, why, spoken.Count);
                        continue;
                    }
                    foreach (var life in lives) told.Add(life);
                    EventHistory.Add(type, bucket, node, true, null, spoken.Count);
                    Speak(spoken[0], type, policy, line);
                }
            }

            foreach (var l in group.Lives)
            {
                if (told.Contains(l) || l.Type == null || !l.Visible) continue;
                Emit(l, null, null);
            }
        }
    }
}
