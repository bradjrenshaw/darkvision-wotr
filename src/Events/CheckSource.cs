using System;
using System.Collections.Generic;
using HarmonyLib;
using Kingmaker.Armies.TacticalCombat; // TacticalCombatHelper
using Kingmaker.ElementsSystem; // ContextData
using Kingmaker.EntitySystem.Entities; // UnitEntityData
using Kingmaker.EntitySystem.Stats; // StatType
using Kingmaker.RuleSystem.Rules; // RuleSkillCheck, RulePartyStatCheck
using Kingmaker.UI.Common; // UIUtility
using Kingmaker.UI.Models.Log; // GameLogDisabled
using Kingmaker.UI.Models.Log.CombatLog_ThreadSystem; // CombatLogMessage
using Kingmaker.UI.Models.Log.CombatLog_ThreadSystem.LogThreads.Base; // BaseRollSkillCheckLogThread
using Kingmaker.UI.Models.Log.CombatLog_ThreadSystem.LogThreads.Combat; // RollSkillCheckLogThread
using UnityEngine;
using WrathAccess.Exploration.Overlays; // EventsSystem

namespace WrathAccess.Events
{
    /// <summary>The same skill check made by one or more creatures at the same moment (every party
    /// member who knows the lore rolls for each creature met), as one line. Spoken in sequence like a
    /// game message: the game prints what came of it (a lock picked, a trap disarmed) as its next line.</summary>
    [EventSettings("Skill checks", "checks", Text = true, SilencedWhenCovered = true, LogGroup = "checks", HasDetail = true)]
    internal sealed class SkillCheckEvent : ModEvent
    {
        internal sealed class Roll
        {
            public UnitEntityData Unit;
            public string Name;
            public bool Success;
            public int Rolled;
            public List<Breakdown> Breakdowns;
        }

        public readonly string Skill;
        public readonly int Against;
        public readonly List<Roll> Rolls = new List<Roll>();

        public SkillCheckEvent(string skill, int against) { Skill = skill; Against = against; }

        /// <summary>One creature's roll: "Seelah: Lore (Religion) succeeded, 16 against 13".</summary>
        public string Line(Roll r, bool numbers)
        {
            string line = Loc.T(r.Success ? "event.check.passed" : "event.check.failed", new { name = r.Name, skill = Skill });
            return numbers ? Loc.T("event.check.roll", new { line, roll = r.Rolled, against = Against }) : line;
        }

        public override Message GetMessage()
        {
            if (Rolls.Count == 0) return null;
            var detail = EventSettings.Detail(EventsSystem.Current?.Tree, Type, "text", EventSettings.CurrentState());
            bool numbers = detail == EventDetail.Full;
            if (Rolls.Count == 1)
            {
                return Message.Raw(Line(Rolls[0], numbers));
            }
            var parts = new List<string>();
            foreach (bool success in new[] { true, false })
            {
                var names = new List<string>();
                foreach (var r in Rolls)
                    if (r.Success == success)
                        names.Add(numbers ? Loc.T("event.check.item", new { name = r.Name, roll = r.Rolled }) : r.Name);
                if (names.Count > 0)
                    parts.Add(Loc.T(success ? "event.check.who_passed" : "event.check.who_failed", new { names = string.Join(", ", names.ToArray()) }));
            }
            string body = string.Join("; ", parts.ToArray());
            return Message.Raw(Loc.T(numbers ? "event.check.many.roll" : "event.check.many", new { skill = Skill, body, against = Against }));
        }
    }

    /// <summary>
    /// Skill checks, taken where the game's log turns them into text: both methods run only after the
    /// game's own filters (silent checks, failed perception hidden by an option), so the same checks
    /// are told, but as facts. The skinning thread shares them and keeps its own lines. The log works
    /// through its queue over a few frames, hence the short wait for checks that belong together.
    /// </summary>
    [HarmonyPatch(typeof(BaseRollSkillCheckLogThread))]
    internal static class CheckSource
    {
        private sealed class Group { public StatType Stat; public SkillCheckEvent Event; public float LastAdded, Opened; }
        private static readonly List<Group> _open = new List<Group>();
        private const float Quiet = 0.15f;
        private const float Lifetime = 1f;

        [HarmonyPrefix, HarmonyPatch("LogRuleSkillCheck")]
        private static void Single(BaseRollSkillCheckLogThread __instance, RuleSkillCheck check)
        {
            if (check != null) Add(__instance, check.Initiator, check.StatType, check.Success, check.RollResult, check.NonNegativeDC);
        }

        [HarmonyPrefix, HarmonyPatch("HandleEvent", new[] { typeof(RulePartyStatCheck) })]
        private static void Party(BaseRollSkillCheckLogThread __instance, RulePartyStatCheck check)
        {
            if (check != null) Add(__instance, check.Roller, check.StatType, check.Success, check.RollResult, check.NonNegativeDC);
        }

        private static void Add(BaseRollSkillCheckLogThread thread, UnitEntityData unit, StatType stat, bool success, int rolled, int against)
        {
            try
            {
                if (!(thread is RollSkillCheckLogThread) || unit == null || !Main.Enabled) return;
                if (TacticalCombatHelper.IsActive || (bool)ContextData<GameLogDisabled>.Current) return;
                Add(unit, stat, success, rolled, against);
            }
            catch (Exception e) { Main.Log?.Error("[events] skill check: " + e); }
        }

        internal static void Add(UnitEntityData unit, StatType stat, bool success, int rolled, int against)
        {
            float now = Time.realtimeSinceStartup;
            Group group = null;
            // Someone rolling the same check again starts a new line (another creature, another try).
            foreach (var g in _open)
                if (g.Stat == stat && g.Event.Against == against && !g.Event.Rolls.Exists(r => r.Unit == unit)) { group = g; break; }
            if (group == null)
            {
                group = new Group { Stat = stat, Opened = now, Event = new SkillCheckEvent(UIUtility.GetStatText(stat), against) };
                _open.Add(group);
            }
            _last = new SkillCheckEvent.Roll { Unit = unit, Name = unit.CharacterName, Success = success, Rolled = rolled };
            group.Event.Rolls.Add(_last);
            group.LastAdded = now;
        }

        // The roll whose line the game is about to add to its log: that line carries the breakdown.
        private static SkillCheckEvent.Roll _last;

        public static void Explain(CombatLogMessage line)
        {
            if (_last != null && line != null) _last.Breakdowns = new List<Breakdown> { new Breakdown { Line = () => line } };
            _last = null;
        }

        public static void Reset() { _open.Clear(); _last = null; }

        /// <summary>Anything else the game's log says is waiting behind the checks made before it.</summary>
        public static void Flush() => Close(true);

        public static void Tick() => Close(false);

        private static void Close(bool all)
        {
            if (_open.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            for (int i = 0; i < _open.Count; i++)
            {
                var g = _open[i];
                if (!all && now - g.LastAdded < Quiet && now - g.Opened < Lifetime) continue;
                _open.RemoveAt(i--);
                EventDispatcher.Raise(g.Event);
            }
        }
    }
}
