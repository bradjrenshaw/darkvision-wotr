using System;
using System.Collections.Generic;
using Kingmaker; // Game
using Kingmaker.Armies.TacticalCombat; // TacticalCombatHelper
using Kingmaker.Blueprints.Root.Strings; // UIStrings
using Kingmaker.Blueprints.Root.Strings.GameLog; // GameLogStrings
using Kingmaker.EntitySystem.Entities; // UnitEntityData
using Kingmaker.PubSubSystem;
using Kingmaker.RuleSystem.Rules; // RuleInitiativeRoll, RuleSkillCheck
using Kingmaker.UnitLogic; // GetRider
using UnityEngine;

namespace WrathAccess.Events
{
    // The steps of a fight. All of them are spoken one after another like the game's own messages
    // (never over each other), because their order is what they say: "Combat started", the turn
    // order, the round, whose turn it is.

    internal abstract class FlowEvent : ModEvent
    {
        private readonly string _text;
        protected FlowEvent(string text) { _text = text; }
        public override Message GetMessage() => Message.Raw(_text);
    }

    [EventSettings("Combat started", "combat", Text = true, LogGroup = "combat")]
    internal sealed class CombatStartedEvent : FlowEvent { public CombatStartedEvent(string text) : base(text) { } }

    [EventSettings("Combat ended", "combat", Text = true, LogGroup = "combat")]
    internal sealed class CombatEndedEvent : FlowEvent { public CombatEndedEvent(string text) : base(text) { } }

    /// <summary>The initiative rolls that came in together, as one line in acting order.</summary>
    [EventSettings("Turn order", "combat", Text = true, LogGroup = "combat")]
    internal sealed class TurnOrderEvent : FlowEvent { public TurnOrderEvent(string text) : base(text) { } }

    [EventSettings("Rounds", "combat", Text = true)]
    internal sealed class RoundStartedEvent : FlowEvent { public RoundStartedEvent(string text) : base(text) { } }

    [EventSettings("Your party's turns", "combat", Text = true)]
    internal sealed class PartyTurnEvent : FlowEvent { public PartyTurnEvent(string text) : base(text) { } }

    [EventSettings("Other creatures' turns", "combat", Text = true)]
    internal sealed class OtherTurnEvent : FlowEvent { public OtherTurnEvent(string text) : base(text) { } }

    [EventSettings("End of your party's turns", "combat", Text = true)]
    internal sealed class TurnEndedEvent : FlowEvent { public TurnEndedEvent(string text) : base(text) { } }

    /// <summary>
    /// The source for combat starting and ending, rounds, and the turn order. Whose turn it is comes
    /// from <see cref="WrathAccess.Exploration.CombatMode.TickTurn"/>, which watches the live turn.
    ///
    /// The game reports the first round from INSIDE its "combat started" signal, so whichever
    /// arrives first announces the start. Army battles keep the game's own lines.
    /// </summary>
    internal sealed class CombatFlow : IPartyCombatHandler, ITurnBasedModeHandler, IUnitInitiativeHandler, IGlobalSubscriber
    {
        private static CombatFlow _instance;

        private bool _inCombat;
        private readonly List<KeyValuePair<UnitEntityData, int>> _rolls = new List<KeyValuePair<UnitEntityData, int>>();
        // Rolled, but not seen yet: told when they come into view, as the game's initiative bar shows them.
        private readonly List<KeyValuePair<UnitEntityData, int>> _hidden = new List<KeyValuePair<UnitEntityData, int>>();
        private int _rolledFrame;
        private bool _orderTold;

        public static void Initialize()
        {
            if (_instance != null) return;
            // A reload in the middle of a fight is not the start of one.
            bool fighting = Game.Instance?.Player?.IsInCombat ?? false;
            _instance = new CombatFlow { _inCombat = fighting, _orderTold = fighting };
            EventBus.Subscribe(_instance);
        }

        public static void Shutdown()
        {
            if (_instance == null) return;
            EventBus.Unsubscribe(_instance);
            _instance = null;
        }

        private static bool Quiet => !Main.Enabled || TacticalCombatHelper.IsActive;

        public void HandlePartyCombatStateChanged(bool inCombat)
        {
            try
            {
                if (inCombat) { Started(); return; }
                if (!_inCombat) return;
                Ended();
                if (!Quiet) EventDispatcher.Raise(new CombatEndedEvent(Text(GameLogStrings.Instance.CombatEnded.Message)));
            }
            catch (Exception e) { Main.Log?.Error("[events] combat state: " + e); }
        }

        private void Ended()
        {
            _inCombat = false;
            _orderTold = false;
            _rolls.Clear();
            _hidden.Clear();
        }

        private void Started()
        {
            if (_inCombat) return;
            _inCombat = true;
            if (!Quiet) EventDispatcher.Raise(new CombatStartedEvent(Text(GameLogStrings.Instance.CombatStarted.Message)));
        }

        // Each surpriser gets one action in this round, so it is worth knowing.
        public void HandleSurpriseRoundStarted() => Round(() => Text(UIStrings.Instance.TurnBasedTexts.SurpriseRound));

        public void HandleRoundStarted(int round) => Round(() => Text(UIStrings.Instance.TurnBasedTexts.Round) + " " + round);

        private void Round(Func<string> text)
        {
            try
            {
                Started();
                // A new round means the last turn of the old one is over; say so first.
                WrathAccess.Exploration.CombatMode.TurnOver();
                if (!Quiet) EventDispatcher.Raise(new RoundStartedEvent(text()));
            }
            catch (Exception e) { Main.Log?.Error("[events] round: " + e); }
        }

        public void HandleTurnStarted(UnitEntityData unit) { }
        public void HandleUnitControlChanged(UnitEntityData unit) { }
        public void HandleUnitNotSurprised(UnitEntityData unit, RuleSkillCheck perceptionCheck) { }

        /// <summary>The round counter the game also shows as an on-screen notice: ours to say.</summary>
        public static bool IsRoundNotice(string text)
        {
            if (string.IsNullOrEmpty(text) || Quiet || !WrathAccess.Exploration.CombatMode.InTurnBased) return false;
            string round = Text(UIStrings.Instance.TurnBasedTexts.Round) + " ";
            return text.StartsWith(round, StringComparison.Ordinal) && int.TryParse(text.Substring(round.Length), out _);
        }

        // ---- turn order ----

        public void HandleUnitRollsInitiative(RuleInitiativeRoll roll)
        {
            if (roll?.Initiator == null || Quiet) return;
            _rolls.Add(new KeyValuePair<UnitEntityData, int>(roll.Initiator, roll.Result));
            _rolledFrame = Time.frameCount;
        }

        public static void Tick() => _instance?.TickInstance();

        private void TickInstance()
        {
            // A save loaded out of a fight ends it without a signal.
            if (_inCombat && Game.Instance?.Player?.IsInCombat != true) Ended();
            for (int i = _hidden.Count - 1; i >= 0; i--)
            {
                var unit = _hidden[i].Key;
                bool gone = unit.Descriptor.State.IsDead || !unit.IsInCombat;
                if (!gone && !Shown(unit)) continue;
                if (!gone) { _rolls.Add(_hidden[i]); _rolledFrame = Time.frameCount; } // those seen together are told together
                _hidden.RemoveAt(i);
            }
            // The game sorts its turn order on its own next update after the rolls.
            if (_rolls.Count == 0 || Time.frameCount < _rolledFrame + 2) return;
            try
            {
                foreach (var r in _rolls) if (!Shown(r.Key) && r.Key.GetRider() == null) _hidden.Add(r);
                var line = OrderLine(_rolls, _orderTold);
                if (line != null)
                {
                    EventDispatcher.Raise(new TurnOrderEvent(line));
                    _orderTold = true;
                }
            }
            catch (Exception e) { Main.Log?.Error("[events] turn order: " + e); }
            _rolls.Clear();
        }

        internal static string OrderLine(List<KeyValuePair<UnitEntityData, int>> rolls, bool joining)
        {
            // In turn-based mode the game's own order (it settles ties and late arrivals); in real
            // time there are no turns, so by roll.
            var order = new List<UnitEntityData>();
            if (WrathAccess.Exploration.CombatMode.InTurnBased) order.AddRange(Game.Instance.TurnBasedCombatController.SortedUnits);
            var shown = rolls.FindAll(r => Shown(r.Key));
            if (shown.Count == 0) return null;
            var place = new Dictionary<UnitEntityData, int>();
            for (int i = 0; i < shown.Count; i++)
            {
                int at = order.IndexOf(shown[i].Key);
                place[shown[i].Key] = at >= 0 ? at : order.Count + i;
            }
            shown.Sort((a, b) =>
            {
                int byPlace = order.Count > 0 ? 0 : b.Value.CompareTo(a.Value);
                return byPlace != 0 ? byPlace : place[a.Key].CompareTo(place[b.Key]);
            });
            var items = new List<string>();
            foreach (var r in shown) items.Add(Loc.T("event.order.item", new { name = r.Key.CharacterName, roll = r.Value }));
            string list = string.Join(", ", items.ToArray());
            return Loc.T(joining ? "event.order.joining" : "event.order", new { list });
        }

        // What the game's own initiative bar leaves out: mounts (they act with the rider) and
        // creatures the player cannot see.
        private static bool Shown(UnitEntityData unit)
        {
            if (unit.GetRider() != null) return false;
            return unit.IsPlayerFaction || unit.IsVisibleForPlayer || unit.IsSummoned();
        }

        private static string Text(string gameText) => TextUtil.StripRichText(gameText ?? "");
    }
}
