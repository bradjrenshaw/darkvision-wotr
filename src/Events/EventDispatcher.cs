using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using WrathAccess.Exploration.Overlays;
using WrathAccess.Speech;

namespace WrathAccess.Events
{
    /// <summary>
    /// The events pipeline (docs/design/events-system.md, 4.1): sources raise facts
    /// (<see cref="ModEvent"/>) here; once a frame they are grouped into actions, each finished action
    /// is looked up in the engaged overlay's event settings for the current game state, rendered, and
    /// spoken or not; every action is recorded in <see cref="EventHistory"/> either way.
    ///
    /// Groups: SIMPLE (one fact, finished at once), BURST (lines of the same burst group that arrive
    /// together with nothing linking them: the items from one container, the experience lines;
    /// finished when a short window passes with nothing new), and the ACTIONS of a fight (a weapon
    /// attack, a full attack, what a spell did, a lasting effect's tick, with the deaths they
    /// cause), which <see cref="Grouping.ActionGrouper{TFact}"/> collects; see the other half of
    /// this class.
    ///
    /// Speech never interrupts. A creature's event is spoken at the creature when positional audio is
    /// on for it, otherwise flat on the events queue (synthesizer voices overlap, as a fight needs);
    /// game messages are spoken one after another on the main queue, in their own configured voice.
    /// </summary>
    internal static partial class EventDispatcher
    {
        private static readonly List<ModEvent> _pending = new List<ModEvent>();

        private sealed class Burst
        {
            public string Id;
            public readonly List<ModEvent> Facts = new List<ModEvent>();
            public float Opened, LastAdded;
        }
        private static readonly List<Burst> _bursts = new List<Burst>();
        private const float BurstQuiet = 0.3f;    // seconds with nothing new before a burst is finished
        private const float BurstLifetime = 1.5f; // and never held longer than this (real time)

        // When the last few lines were spoken: the measure of "a lot is happening" for ambient events.
        private static readonly Queue<float> _spokenAt = new Queue<float>();
        private const float BusyWindow = 1.5f;
        private const int BusyCount = 4;

        public static void Raise(ModEvent e)
        {
            if (e == null) return;
            e.RaisedAt = Time.realtimeSinceStartup;
            _pending.Add(e);
        }

        /// <summary>Same-image reload: drop anything half-collected.</summary>
        public static void Reset()
        {
            _pending.Clear();
            _bursts.Clear();
            _spokenAt.Clear();
            Actions.Reset();
            _closed.Clear();
            CheckSource.Reset();
        }

        public static void Tick()
        {
            CheckSource.Tick();
            if (_pending.Count > 0)
            {
                // Only what is present now; anything raised while we work waits for the next frame.
                int n = _pending.Count;
                for (int i = 0; i < n; i++)
                {
                    try { Route(_pending[i]); }
                    catch (Exception ex) { Main.Log?.Error("[events] route failed: " + ex); }
                }
                _pending.RemoveRange(0, n);
            }
            if (_bursts.Count > 0) CloseBursts();
            TickActions();
        }

        // ---- grouping ----

        private static void Route(ModEvent e)
        {
            if (!Main.Enabled) return;
            var type = e.Type;
            if (type == null) { Main.Log?.Warning("[events] " + e.GetType().Name + " has no event type"); return; }
            // What the player cannot perceive never enters the pipeline, the history included.
            if (!e.Visible) return;

            if (type.Burst == null) { Emit(e, null, null); return; }

            Burst burst = null;
            foreach (var b in _bursts) if (b.Id == type.Burst) { burst = b; break; }
            if (burst == null)
            {
                burst = new Burst { Id = type.Burst, Opened = e.RaisedAt };
                _bursts.Add(burst);
            }
            burst.Facts.Add(e);
            burst.LastAdded = e.RaisedAt;
        }

        private static void CloseBursts()
        {
            float now = Time.realtimeSinceStartup;
            for (int i = _bursts.Count - 1; i >= 0; i--)
            {
                var b = _bursts[i];
                if (now - b.LastAdded < BurstQuiet && now - b.Opened < BurstLifetime) continue;
                _bursts.RemoveAt(i);
                try { Emit(b.Facts[0], b.Facts, b.Id); }
                catch (Exception ex) { Main.Log?.Error("[events] burst failed: " + ex); }
            }
        }

        // ---- policy, rendering, output ----

        // One finished action: a single fact, or a burst (facts non-null; lead = its first fact).
        private static void Emit(ModEvent lead, List<ModEvent> facts, string burstId)
        {
            var system = EventsSystem.Current;
            var tree = system?.Tree;
            int state = EventSettings.CurrentState();
            bool covered = !OverlayManager.Exploring;

            string reason = null;
            if (system == null) reason = "no settings";
            else if (!system.On) reason = "events off";

            // Each fact answers for itself (a burst can mix types: the party's experience line and
            // the characters'); the action speaks with the first fact that may speak.
            var texts = new List<string>();
            ModEvent speaker = null;
            var policy = default(EventPolicy);
            string firstReason = null;
            int count = facts != null ? facts.Count : 1;
            for (int i = 0; i < count; i++)
            {
                var f = facts != null ? facts[i] : lead;
                string text = null;
                try { text = f.GetMessage()?.Resolve(); } catch (Exception ex) { Main.Log?.Error("[events] message failed: " + ex.Message); }
                if (string.IsNullOrWhiteSpace(text)) continue;

                var type = f.Type;
                string bucket = EventTypes.Bucket(type, f.Source);
                string why = reason;
                var p = default(EventPolicy);
                if (why == null)
                {
                    p = EventSettings.Resolve(tree, type, bucket, state);
                    if (covered && type.SilencedWhenCovered) why = "covered by a screen";
                    else if (f.Voiced && !EventSettings.ReadVoiced(tree)) why = "voiced by the game";
                    else if (!p.Announce) why = "turned off";
                    else if (!InRange(f, p.MaxDistanceFeet)) why = "too far";
                }
                if (why != null)
                {
                    if (firstReason == null) firstReason = why;
                    if (facts == null) EventHistory.Add(type, bucket, text, false, why, 1);
                    continue;
                }
                texts.Add(text);
                if (speaker == null) { speaker = f; policy = p; }
            }

            var leadType = lead.Type;
            string leadBucket = EventTypes.Bucket(leadType, lead.Source);
            if (speaker == null)
            {
                if (facts != null) EventHistory.Add(leadType, leadBucket, Join(facts), false, firstReason ?? "nothing to say", count);
                return;
            }

            string line;
            if (texts.Count == 1) line = texts[0];
            else if (EventSettings.Summarize(tree, leadType.Category, burstId))
                line = Loc.T("event.burst." + burstId, new { count = texts.Count, first = texts[0] });
            else line = string.Join(". ", texts.ToArray());

            var spokenType = speaker.Type;
            string spokenBucket = EventTypes.Bucket(spokenType, speaker.Source);
            if (policy.Priority == EventPriority.Ambient && Busy())
            {
                EventHistory.Add(spokenType, spokenBucket, line, false, "dropped, a lot is being spoken", texts.Count);
                return;
            }
            EventHistory.Add(spokenType, spokenBucket, line, true, null, texts.Count);
            Speak(speaker, spokenType, policy, line);
        }

        private static string Join(List<ModEvent> facts)
        {
            var sb = new StringBuilder();
            foreach (var f in facts)
            {
                string t = null;
                try { t = f.GetMessage()?.Resolve(); } catch { }
                if (string.IsNullOrWhiteSpace(t)) continue;
                if (sb.Length > 0) sb.Append(". ");
                sb.Append(t);
            }
            return sb.ToString();
        }

        private static void Speak(ModEvent e, EventType type, EventPolicy policy, string line)
        {
            e.Spoken = true;
            SpeechManager.Tap(line); // dev speech log: events speak through a config, not Tts.Speak
            _spokenAt.Enqueue(Time.realtimeSinceStartup);
            var config = SpeechConfigRegistry.Get(policy.ConfigId);
            bool urgent = policy.Priority == EventPriority.Urgent;

            // A line of the game's text: one after another on the main queue (they are sentences, and
            // several arrive in one frame), ahead of what is waiting there when urgent.
            if (type.Text)
            {
                if (!config.Output(line, false, front: urgent)) SpeechManager.Output(line);
                return;
            }
            var position = e.Position;
            bool positional = policy.Positional && e.Source != EventSources.None && position != Vector3.zero;
            if (positional && SpeechManager.SpeakEventAt(config, line, position)) return;
            if (SpeechManager.SpeakEvent(config, line, urgent)) return;
            config.Output(line, false); // no events queue yet: the main queue is better than silence
        }

        private static bool Busy()
        {
            float now = Time.realtimeSinceStartup;
            while (_spokenAt.Count > 0 && now - _spokenAt.Peek() > BusyWindow) _spokenAt.Dequeue();
            return _spokenAt.Count >= BusyCount;
        }

        // The spoken radius (feet, 0 = unlimited), measured from the same "ears" positional playback
        // uses (cursor if placed, else player). Events with no creature or no position always pass.
        private static bool InRange(ModEvent e, int maxFeet)
        {
            if (maxFeet <= 0 || e.Source == EventSources.None) return true;
            var p = e.Position;
            if (p == Vector3.zero) return true;
            var from = WrathAccess.Exploration.Cursor.Has
                ? WrathAccess.Exploration.Cursor.Position.Value
                : WrathAccess.Exploration.Overlays.Cursor.PlayerPosition;
            float dx = p.x - from.x, dz = p.z - from.z;
            return WrathAccess.Exploration.Geo.Feet(Mathf.Sqrt(dx * dx + dz * dz)) <= maxFeet;
        }
    }

    /// <summary>
    /// One record of what happened, whatever any overlay chose to speak (global on purpose). Holds
    /// every finished action the player could perceive, with whether it was spoken and, if not, why.
    /// The history screen reads this later; for now the dev server's /events route does.
    /// </summary>
    internal static class EventHistory
    {
        internal sealed class Entry
        {
            public float Time;
            public int Frame;
            public int State;
            public string Type, Category, Bucket, Text, Reason;
            public bool Spoken;
            public int Count;
        }

        private const int Cap = 400;
        private static readonly List<Entry> _entries = new List<Entry>(Cap);

        public static IReadOnlyList<Entry> Entries => _entries;

        public static void Clear() => _entries.Clear();

        public static void Add(EventType type, string bucket, string text, bool spoken, string reason, int count)
        {
            if (_entries.Count >= Cap) _entries.RemoveRange(0, Cap / 4);
            _entries.Add(new Entry
            {
                Time = UnityEngine.Time.realtimeSinceStartup,
                Frame = UnityEngine.Time.frameCount,
                State = EventSettings.CurrentState(),
                Type = type?.Id, Category = type?.Category, Bucket = bucket,
                Text = text, Spoken = spoken, Reason = reason, Count = count,
            });
        }

        /// <summary>The newest <paramref name="max"/> entries, oldest first, one per line (dev tooling).</summary>
        public static string Dump(int max)
        {
            var sb = new StringBuilder();
            int from = Math.Max(0, _entries.Count - Math.Max(1, max));
            for (int i = from; i < _entries.Count; i++)
            {
                var e = _entries[i];
                sb.Append("f=").Append(e.Frame).Append(' ').Append(EventSettings.States[e.State]).Append(' ')
                  .Append(e.Category).Append('/').Append(e.Type).Append(' ').Append(e.Bucket)
                  .Append(e.Count > 1 ? " x" + e.Count : "")
                  .Append(e.Spoken ? " SPOKEN" : " silent (" + e.Reason + ")")
                  .Append(": ").Append(e.Text).Append('\n');
            }
            return sb.Length == 0 ? "(no events yet)\n" : sb.ToString();
        }
    }
}
