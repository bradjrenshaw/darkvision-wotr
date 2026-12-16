using System;
using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities; // UnitEntityData
using Kingmaker.UI.Models.Log.CombatLog_ThreadSystem; // CombatLogMessage
using Owlcat.Runtime.UI.Tooltips; // TooltipBaseTemplate
using UnityEngine;
using WrathAccess.Exploration; // Geo

namespace WrathAccess.Events
{
    /// <summary>Which unit a "sourced" event concerns, relative to the player — each gets its own
    /// settings (enable + speech config) so e.g. enemy damage can read in a different voice from party
    /// damage. A sourceless event (room changed) is <see cref="None"/>.</summary>
    [Flags]
    internal enum EventSources
    {
        None = 0,
        Party = 1,
        Enemy = 2,
        Neutral = 4,
        All = Party | Enemy | Neutral,
    }

    /// <summary>Declares one of the mod's own event types: a display label, the category it is
    /// configured with (an id from <see cref="EventTypes"/>), and which creature buckets it can fall in
    /// (<see cref="EventSources.None"/> = it never concerns one creature). Discovered by
    /// <see cref="EventTypes"/>; the settings key is the class name without "Event", in snake case.</summary>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    internal sealed class EventSettingsAttribute : Attribute
    {
        public string Label { get; }
        public string Category { get; }
        public EventSources Sources { get; }
        /// <summary>A line of the game's own text (the "text" bucket, spoken one after another).</summary>
        public bool Text { get; set; }
        /// <summary>Not spoken while one of our screens covers the game.</summary>
        public bool SilencedWhenCovered { get; set; }
        /// <summary>The "game message" preset group it answers to, if any.</summary>
        public string LogGroup { get; set; }
        /// <summary>Can be spoken at several levels of detail.</summary>
        public bool HasDetail { get; set; }
        public EventSettingsAttribute(string label, string category, EventSources sources = EventSources.None)
        { Label = label; Category = category; Sources = sources; }
    }

    /// <summary>
    /// One FACT: a thing that happened (a game event we hook, a line the game printed, or something we
    /// raise ourselves). Facts go to <see cref="EventDispatcher"/>, which groups them into actions,
    /// decides from the engaged overlay's event settings whether and how each is spoken, and records
    /// them in <see cref="EventHistory"/>. See docs/design/events-system.md.
    /// </summary>
    internal abstract class ModEvent
    {
        /// <summary>The kind of event this is: what its settings and history entry are keyed by.</summary>
        public virtual EventType Type => EventTypes.ForClass(GetType());

        /// <summary>The game is playing this line aloud itself (a voice-acted bark).</summary>
        public virtual bool Voiced => false;

        /// <summary>When it was raised (real time, so a pause does not hold anything back).</summary>
        internal float RaisedAt;

        /// <summary>The game's log line(s) for the rolls behind this, asked for the breakdown they show on
        /// hover when the history writes it down (<see cref="EventHistory"/>).</summary>
        internal List<Breakdown> Breakdowns;
        internal void Explain(Func<CombatLogMessage> line, bool nested = false)
            => (Breakdowns ?? (Breakdowns = new List<Breakdown>())).Add(new Breakdown { Line = line, Nested = nested });

        /// <summary>What it is about, as the game describes it (a spell, a condition, an item).</summary>
        internal Func<TooltipBaseTemplate> Tooltip;

        /// <summary>Set once a line led by this fact has been spoken.</summary>
        internal bool Spoken;

        /// <summary>The unit this event concerns (source classification + world position); null = sourceless.</summary>
        public virtual UnitEntityData Unit => null;

        /// <summary>The spoken line, or null/empty to skip.</summary>
        public abstract Message GetMessage();

        /// <summary>World position, for (future) positional playback.</summary>
        public virtual Vector3 Position => Unit != null ? Geo.Live(Unit) : Vector3.zero;

        /// <summary>This event's source bucket (Party/Enemy/Neutral), or None for a sourceless event.</summary>
        public EventSources Source => Classify(Unit);

        /// <summary>Whether this event should be READ right now, given perceptibility — the dispatcher
        /// drops it when false. Default: sourceless events and PARTY units always read (you can see party
        /// portraits/conditions at any time); enemy/neutral units read only while you can actually
        /// perceive them (in game + visible to the player). Override for event-specific rules.</summary>
        public virtual bool Visible
        {
            get
            {
                var u = Unit;
                if (u == null || Source == EventSources.Party) return true;
                try { return u.IsInGame && u.IsVisibleForPlayer; }
                catch { return true; } // no fog/visibility system here → don't suppress
            }
        }

        public static EventSources Classify(UnitEntityData u)
            => u == null ? EventSources.None
             : u.IsPlayerFaction ? EventSources.Party
             : u.IsPlayersEnemy ? EventSources.Enemy
             : EventSources.Neutral;
    }
}
