using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace WrathAccess.Events.Grouping
{
    // BCL-only on purpose (no Unity, no game types): the tests project compiles this folder directly
    // and replays recorded sequences through it. Everything the game knows arrives as opaque objects
    // (compared by reference) and times as plain seconds.

    /// <summary>What a group of facts is (docs/design/events-system.md, 4.3).</summary>
    public enum ActionKind
    {
        /// <summary>One thing on its own: damage with nothing linking it, a death with no cause.</summary>
        Simple,
        /// <summary>What one lasting effect (a cloud, a burning buff, a pit) did in one frame.</summary>
        Tick,
        /// <summary>One weapon attack.</summary>
        Swing,
        /// <summary>The attacks of one full attack against one target.</summary>
        FullAttack,
        /// <summary>What one cast of a spell or ability did.</summary>
        Cast,
    }

    public enum CloseReason
    {
        /// <summary>The game said the action is over (the swing resolved, the cast finished, the
        /// attack command ended), or it is the kind that ends with its frame.</summary>
        Finished,
        /// <summary>A full attack moved on to another target.</summary>
        TargetChanged,
        /// <summary>A full attack's target went down.</summary>
        TargetDown,
        /// <summary>Held as long as allowed; anything later is spoken as a continuation.</summary>
        Timeout,
        /// <summary>The game was paused: the player wants to hear what has happened so far.</summary>
        Paused,
    }

    /// <summary>How the attacks of a full attack are reported.</summary>
    public enum FullAttackMode
    {
        /// <summary>One line when the attacks on a target are over.</summary>
        Total,
        /// <summary>Each attack as it lands.</summary>
        Each,
        /// <summary>Each attack as it lands, then the total.</summary>
        EachThenTotal,
    }

    /// <summary>A finished (or still collecting) action: its facts in arrival order.</summary>
    public sealed class ActionGroup<TFact>
    {
        public ActionKind Kind;
        /// <summary>The swing, attack command, cast or lasting effect; null for a simple action.</summary>
        public object Key;
        /// <summary>What happened: the damage and the misses, in order.</summary>
        public readonly List<TFact> Facts = new List<TFact>();
        /// <summary>Creatures that went down (or got up) because of this action, one fact each.</summary>
        public readonly List<TFact> Lives = new List<TFact>();
        internal readonly List<object> LifeUnits = new List<object>();
        /// <summary>A full attack reported as each attack AND a total: this is the total, so what
        /// the single attacks already said (a death) is not said again.</summary>
        public bool AfterEach;
        public float Opened;
        public CloseReason Closed;
        internal bool CloseRequested;
        internal CloseReason RequestedReason;
        internal bool Done;
    }

    /// <summary>
    /// Collects facts into actions and decides when each action is complete. Fed synchronously, in
    /// the order the game reports things; <see cref="Tick"/> runs once a frame BEFORE the game does
    /// anything in that frame, so "the end of the frame in which the close signal came" (the moment
    /// deaths decided later in that frame have arrived) is simply the next Tick.
    ///
    /// Grouping is only for things that finish together within a short span. Nothing is held for a
    /// lasting effect: each of its ticks is its own action.
    /// </summary>
    public sealed class ActionGrouper<TFact>
    {
        /// <summary>Longest a cast's results are held after the first one (seconds, real time).</summary>
        public float CastHold = 1.0f;
        /// <summary>Longest a swing waits for its result (an arrow in flight).</summary>
        public float SwingHold = 3.0f;
        /// <summary>Longest a full attack's total waits with nothing happening.</summary>
        public float FullAttackIdle = 3.0f;

        private sealed class RefComparer : IEqualityComparer<object>
        {
            bool IEqualityComparer<object>.Equals(object a, object b) => ReferenceEquals(a, b);
            int IEqualityComparer<object>.GetHashCode(object o) => RuntimeHelpers.GetHashCode(o);
        }
        private static readonly RefComparer Ref = new RefComparer();

        private sealed class CastState { public ActionGroup<TFact> Group; public bool Ended; public float Started, FirstResult; }
        private sealed class SwingState
        {
            public object Command, Target;
            public bool InTotal, Alone, Resolved;
            public float Started;
            public ActionGroup<TFact> Group;
        }
        private sealed class CommandState
        {
            public ActionGroup<TFact> Segment;
            public object Target;
            public int Pending;
            public bool Ended, AfterEach;
            public float LastActivity;
        }

        private readonly Dictionary<object, CastState> _casts = new Dictionary<object, CastState>(Ref);
        private readonly Dictionary<object, SwingState> _swings = new Dictionary<object, SwingState>(Ref);
        private readonly Dictionary<object, CommandState> _commands = new Dictionary<object, CommandState>(Ref);
        private readonly List<ActionGroup<TFact>> _open = new List<ActionGroup<TFact>>();
        // Which open group holds a given damage (so a death can find its cause).
        private readonly Dictionary<object, ActionGroup<TFact>> _byDamage = new Dictionary<object, ActionGroup<TFact>>(Ref);
        private readonly List<object> _scratch = new List<object>();
        private readonly List<ActionGroup<TFact>> _totals = new List<ActionGroup<TFact>>();

        public int OpenCount => _open.Count;

        public void Reset()
        {
            _casts.Clear(); _swings.Clear(); _commands.Clear(); _open.Clear(); _byDamage.Clear();
        }

        // ---- signals ----

        public void CastStarted(object cast, float now)
        {
            if (cast == null) return;
            _casts[cast] = new CastState { Started = now };
        }

        public void CastEnded(object cast)
        {
            if (cast != null && _casts.TryGetValue(cast, out var c)) c.Ended = true;
        }

        /// <summary>Is this cast still delivering its effects? (After it has ended, what its lasting
        /// effects do later is not part of it.)</summary>
        public bool CastOpen(object cast)
            => cast != null && _casts.TryGetValue(cast, out var c) && !c.Ended;

        /// <summary>A weapon attack is about to be rolled. <paramref name="command"/> is the attack
        /// command it belongs to when it is one of several attacks of a full attack, else null.</summary>
        public void SwingStarted(object swing, object command, object target, FullAttackMode mode, float now)
        {
            if (swing == null) return;
            var s = new SwingState { Command = command, Target = target, Started = now };
            s.InTotal = command != null && mode != FullAttackMode.Each;
            s.Alone = command == null || mode != FullAttackMode.Total;
            _swings[swing] = s;
            if (!s.InTotal) return;

            if (!_commands.TryGetValue(command, out var c))
                _commands[command] = c = new CommandState();
            // A full attack that moves to another target is two totals, each about one target.
            if (c.Segment != null && !ReferenceEquals(c.Target, target))
            {
                Request(c.Segment, CloseReason.TargetChanged);
                c.Segment = null;
            }
            c.Target = target;
            c.AfterEach = mode == FullAttackMode.EachThenTotal;
            c.Pending++;
            c.LastActivity = now;
        }

        /// <summary>The swing's result is in (hit or miss, melee or ranged).</summary>
        public void SwingResolved(object swing, float now)
        {
            if (swing == null || !_swings.TryGetValue(swing, out var s) || s.Resolved) return;
            s.Resolved = true;
            if (s.Group != null) Request(s.Group, CloseReason.Finished);
            if (s.InTotal && _commands.TryGetValue(s.Command, out var c))
            {
                c.Pending--;
                c.LastActivity = now;
            }
        }

        public void CommandEnded(object command)
        {
            if (command != null && _commands.TryGetValue(command, out var c)) c.Ended = true;
        }

        // ---- facts ----

        /// <summary>
        /// Damage was dealt, or an attack missed. <paramref name="id"/> identifies this damage (what a
        /// later death names as its cause); null for a miss. At most one of the keys applies, in this order: the weapon attack it came
        /// from, the cast delivering it (only while that cast is open), the lasting effect behind it.
        /// </summary>
        public void Damage(TFact fact, object id, object swing, object cast, object effect, float now)
        {
            if (swing != null)
            {
                bool placed = false;
                if (_swings.TryGetValue(swing, out var s))
                {
                    if (s.InTotal && _commands.TryGetValue(s.Command, out var c))
                    {
                        if (c.Segment == null)
                        {
                            c.Segment = Open(ActionKind.FullAttack, s.Command, now);
                            c.Segment.AfterEach = c.AfterEach;
                        }
                        Add(c.Segment, fact, s.Alone ? null : id);
                        c.LastActivity = now;
                        placed = true;
                    }
                    if (s.Alone)
                    {
                        if (s.Group == null || s.Group.Done)
                        {
                            s.Group = Open(ActionKind.Swing, swing, now);
                            if (s.Resolved) Request(s.Group, CloseReason.Finished);
                        }
                        Add(s.Group, fact, id);
                        placed = true;
                    }
                }
                if (!placed)
                {
                    // A swing we never saw start (the mod loaded mid-fight): on its own, this frame.
                    var g = Open(ActionKind.Swing, swing, now);
                    Add(g, fact, id);
                    Request(g, CloseReason.Finished);
                }
                return;
            }

            if (cast != null && _casts.TryGetValue(cast, out var state) && !state.Ended)
            {
                if (state.Group == null || state.Group.Done)
                {
                    state.Group = Open(ActionKind.Cast, cast, now);
                    state.FirstResult = now;
                }
                Add(state.Group, fact, id);
                return;
            }

            if (effect != null)
            {
                // Everything one lasting effect does in one frame is one action.
                ActionGroup<TFact> tick = null;
                foreach (var g in _open)
                    if (g.Kind == ActionKind.Tick && !g.Done && ReferenceEquals(g.Key, effect)) { tick = g; break; }
                if (tick == null)
                {
                    tick = Open(ActionKind.Tick, effect, now);
                    Request(tick, CloseReason.Finished);
                }
                Add(tick, fact, id);
                return;
            }

            var simple = Open(ActionKind.Simple, null, now);
            Add(simple, fact, id);
            Request(simple, CloseReason.Finished);
        }

        /// <summary>
        /// A creature's life state changed. <paramref name="cause"/> is the id of the damage the game
        /// names as its last, when that damage was dealt in this same frame (else null). It attaches
        /// to the action holding that damage; with none, it is an action of its own.
        /// <paramref name="down"/>: the creature died or fell unconscious (as opposed to getting up).
        /// </summary>
        public void Life(TFact fact, object unit, object cause, bool down, float now)
        {
            if (down)
            {
                // Whoever was working through a full attack on this creature is done with it.
                foreach (var c in _commands.Values)
                    if (c.Segment != null && ReferenceEquals(c.Target, unit))
                    {
                        Request(c.Segment, CloseReason.TargetDown);
                        // The total stays reachable through _byDamage until it is emitted.
                        c.Segment = null;
                    }
            }

            ActionGroup<TFact> home = null;
            if (cause != null) _byDamage.TryGetValue(cause, out home);
            if (home == null || home.Done)
            {
                // One action per creature per frame: Dead and back to Conscious in one frame (Death's
                // Door) is one change, judged by what the creature is when it is spoken.
                foreach (var g in _open)
                    if (g.Kind == ActionKind.Simple && !g.Done && g.Facts.Count == 0 && Has(g, unit)) return;
                home = Open(ActionKind.Simple, null, now);
                Request(home, CloseReason.Finished);
            }
            if (Has(home, unit)) return;
            home.Lives.Add(fact);
            home.LifeUnits.Add(unit);
        }

        // ---- the frame ----

        /// <summary>Once a frame, before the game runs: move every action that is complete into
        /// <paramref name="closed"/>, in the order they began.</summary>
        public void Tick(float now, bool paused, List<ActionGroup<TFact>> closed)
        {
            for (int i = 0; i < _open.Count; i++)
            {
                var g = _open[i];
                if (g.CloseRequested) { g.Closed = g.RequestedReason; g.Done = true; continue; }
                switch (g.Kind)
                {
                    case ActionKind.Cast:
                        if (_casts.TryGetValue(g.Key, out var cast))
                        {
                            if (cast.Ended) { Finish(g, CloseReason.Finished); break; }
                            if (now - cast.FirstResult > CastHold) Finish(g, CloseReason.Timeout);
                        }
                        else Finish(g, CloseReason.Timeout);
                        break;
                    case ActionKind.Swing:
                        if (now - g.Opened > SwingHold) Finish(g, CloseReason.Timeout);
                        break;
                    case ActionKind.FullAttack:
                        if (_commands.TryGetValue(g.Key, out var command) && ReferenceEquals(command.Segment, g))
                        {
                            if (command.Ended && command.Pending <= 0) { Finish(g, CloseReason.Finished); command.Segment = null; }
                            else if (now - command.LastActivity > FullAttackIdle) { Finish(g, CloseReason.Timeout); command.Segment = null; }
                        }
                        else Finish(g, CloseReason.Timeout);
                        break;
                }
                if (!g.Done && paused) Finish(g, CloseReason.Paused);
                if (g.Done && g.Kind == ActionKind.FullAttack && _commands.TryGetValue(g.Key, out var owner)
                    && ReferenceEquals(owner.Segment, g))
                    owner.Segment = null;
            }

            if (_open.Count > 0)
            {
                // In the order they began, except that a total spoken after each attack comes after
                // the last of those attacks (it began with the first).
                int kept = 0;
                _totals.Clear();
                for (int i = 0; i < _open.Count; i++)
                {
                    var g = _open[i];
                    if (!g.Done) _open[kept++] = g;
                    else if (g.AfterEach) _totals.Add(g);
                    else closed.Add(g);
                }
                _open.RemoveRange(kept, _open.Count - kept);
                closed.AddRange(_totals);
                _totals.Clear();
                if (closed.Count > 0) Forget();
            }
            Prune(now);
        }

        // ---- helpers ----

        private ActionGroup<TFact> Open(ActionKind kind, object key, float now)
        {
            var g = new ActionGroup<TFact> { Kind = kind, Key = key, Opened = now };
            _open.Add(g);
            return g;
        }

        private void Add(ActionGroup<TFact> g, TFact fact, object id)
        {
            g.Facts.Add(fact);
            if (id != null) _byDamage[id] = g;
        }

        private static bool Has(ActionGroup<TFact> g, object unit)
        {
            foreach (var u in g.LifeUnits) if (ReferenceEquals(u, unit)) return true;
            return false;
        }

        private static void Request(ActionGroup<TFact> g, CloseReason reason)
        {
            if (g.CloseRequested) return;
            g.CloseRequested = true;
            g.RequestedReason = reason;
        }

        private static void Finish(ActionGroup<TFact> g, CloseReason reason)
        {
            g.Closed = reason;
            g.Done = true;
        }

        // Drop the damage ids of actions that have just been handed over.
        private void Forget()
        {
            _scratch.Clear();
            foreach (var kv in _byDamage) if (kv.Value.Done) _scratch.Add(kv.Key);
            foreach (var k in _scratch) _byDamage.Remove(k);
        }

        // Signals that never came (a cast that threw, a command dropped mid-swing) must not pile up.
        private void Prune(float now)
        {
            if (_casts.Count > 0)
            {
                _scratch.Clear();
                foreach (var kv in _casts)
                    if ((kv.Value.Ended && (kv.Value.Group == null || kv.Value.Group.Done)) || now - kv.Value.Started > 60f)
                        _scratch.Add(kv.Key);
                foreach (var k in _scratch) _casts.Remove(k);
            }
            if (_swings.Count > 0)
            {
                _scratch.Clear();
                foreach (var kv in _swings)
                    if ((kv.Value.Resolved && (kv.Value.Group == null || kv.Value.Group.Done)) || now - kv.Value.Started > 10f)
                        _scratch.Add(kv.Key);
                foreach (var k in _scratch) _swings.Remove(k);
            }
            if (_commands.Count > 0)
            {
                _scratch.Clear();
                foreach (var kv in _commands)
                    if (kv.Value.Segment == null && ((kv.Value.Ended && kv.Value.Pending <= 0) || now - kv.Value.LastActivity > 15f))
                        _scratch.Add(kv.Key);
                foreach (var k in _scratch) _commands.Remove(k);
            }
        }
    }
}
