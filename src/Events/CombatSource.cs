using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Kingmaker.Armies.TacticalCombat;      // TacticalCombatHelper
using Kingmaker.Blueprints.Root.Strings;     // UIStrings (why an attack missed)
using Kingmaker.Blueprints.Root.Strings.GameLog; // GameLogStrings (the breakdown of a roll)
using Kingmaker.ElementsSystem;              // ContextData
using Kingmaker.EntitySystem.Entities;       // UnitEntityData
using Kingmaker.PubSubSystem;
using Kingmaker.RuleSystem;                  // RulebookEvent
using Kingmaker.RuleSystem.Rules;            // RuleAttackWithWeapon, RuleAttackWithWeaponResolve
using Kingmaker.RuleSystem.Rules.Damage;     // RuleDealDamage
using Kingmaker.UI.Models.Log;               // GameLogDisabled
using Kingmaker.UnitLogic;                   // UnitLifeState
using Kingmaker.UnitLogic.Abilities;         // AbilityExecutionContext
using Kingmaker.UnitLogic.Commands;          // UnitAttack, UnitUseAbility
using Kingmaker.UnitLogic.Commands.Base;     // UnitCommand
using Kingmaker.UnitLogic.Mechanics;         // MechanicsContext
using UnityEngine;
using WrathAccess.Events.Grouping;
using WrathAccess.Exploration.Overlays;

namespace WrathAccess.Events
{
    /// <summary>
    /// The source for attacks, spells and what they do, and life changes, and for the signals that say
    /// where an action begins and ends (docs/design/events-system.md, 4.3; the ordering was traced in the running game):
    ///
    /// - A weapon attack: its damage names its attack; the attack is over when its "resolve" step
    ///   has run (melee and ranged, hit or miss). Which command an attack belongs to can only be
    ///   seen when the attack starts.
    /// - A spell or ability: everything it does carries its execution context, and the game says
    ///   when a context starts and finishes delivering. What a lasting effect does after that
    ///   (a pit, a cloud) still carries the context, but is not part of the cast.
    /// - A death or loss of consciousness is decided after the damage, later in the same frame,
    ///   never inside it; the creature's "last damage" note is the only link back.
    ///
    /// Everything is handed to the grouper synchronously, in the order the game reports it.
    /// </summary>
    internal sealed partial class CombatSource :
        IDamageHandler, IUnitLifeStateChanged, IAbilityExecutionProcessHandler, IUnitCommandEndHandler,
        IGlobalRulebookHandler<RuleAttackWithWeapon>, IGlobalRulebookHandler<RuleAttackWithWeaponResolve>,
        IGlobalRulebookHandler<RuleAttackRoll>,
        IGlobalSubscriber
    {
        private static CombatSource _instance;

        public static void Initialize()
        {
            if (_instance != null) return;
            _instance = new CombatSource();
            EventBus.Subscribe(_instance);
        }

        public static void Shutdown()
        {
            if (_instance == null) return;
            EventBus.Unsubscribe(_instance);
            _instance = null;
        }

        private static ActionGrouper<ModEvent> Actions => EventDispatcher.Actions;
        private static float Now => Time.realtimeSinceStartup;

        // The game's own "don't narrate this" contract (see EventBusAdapter.LogSuppressed). Army
        // battles keep the game's own lines (they count units lost), so nothing is raised there.
        private static bool Suppressed(RulebookEvent rule = null)
            => !Main.Enabled || TacticalCombatHelper.IsActive || (bool)ContextData<GameLogDisabled>.Current || (rule != null && rule.DisableBattleLog);

        // The damage rules of the current frame: a life change is tied to a damage only when that
        // damage was dealt in the same frame (a companion getting up at the end of a fight still
        // names the blow that dropped them, minutes old).
        private sealed class RefComparer : IEqualityComparer<object>
        {
            bool IEqualityComparer<object>.Equals(object a, object b) => ReferenceEquals(a, b);
            int IEqualityComparer<object>.GetHashCode(object o) => RuntimeHelpers.GetHashCode(o);
        }
        private readonly HashSet<object> _frameDamage = new HashSet<object>(new RefComparer());
        private int _frame = -1;

        private void NoteDamage(object rule)
        {
            if (_frame != Time.frameCount) { _frame = Time.frameCount; _frameDamage.Clear(); }
            _frameDamage.Add(rule);
        }

        // ---- damage ----

        public void HandleDamageDealt(RuleDealDamage damage)
        {
            try
            {
                if (damage?.Target == null || Suppressed(damage)) return;

                var attack = damage.AttackRoll?.RuleAttackWithWeapon;
                var from = From(damage.Reason?.Context, damage.Reason?.Fact);
                bool casting = attack == null && from.Cast != null;

                // A hit that does nothing is worth saying (it is how damage reduction and immunity
                // show); "nothing happened" with no attack or spell behind it is not.
                if (damage.Result <= 0 && (damage.IsFake || (attack == null && !casting))) return;

                string type = attack != null ? "attack" : casting ? "spell_result" : "damage";
                var actor = attack != null ? damage.Initiator : from.Actor;
                string label = attack != null ? null : from.Label ?? Named(damage.SourceAbility?.Name);
                object effect = attack != null || casting ? null : from.Effect ?? damage.SourceArea;

                NoteDamage(damage);
                var e = new DamageFact(type, damage.Target, actor, Math.Max(0, damage.Result), label) { RaisedAt = Now };
                e.Sneak = HasSneak(damage);
                e.Critical = damage.AttackRoll != null && damage.AttackRoll.IsCriticalConfirmed;
                NoteRoll(e, damage.AttackRoll);
                e.SourceTooltip = from.Tooltip;
                bool rollKnown = false;
                if (attack != null)
                {
                    var told = _attacks.GetOrCreateValue(attack);
                    rollKnown = told.Damaged;
                    // One roll can send two arrows (Manyshot); only the first carries the critical.
                    if (told.Damaged) e.Critical = false;
                    told.Damaged = true;
                    Describe(e, attack);
                }
                if (!rollKnown) ExplainRoll(e, damage.AttackRoll);
                e.Explain(() => GameLogStrings.Instance.Damage.GetData(damage), nested: true);
                Actions.Damage(e, damage, attack, casting ? from.Cast : null, effect, Now);
            }
            catch (Exception ex) { Main.Log?.Error("[events] damage: " + ex); }
        }

        private static void NoteRoll(ActionFact e, RuleAttackRoll roll)
        {
            if (roll == null || roll.AutoHit || roll.AutoMiss || roll.D20 == null || roll.TargetAC <= 0) return;
            e.Rolled = roll.Roll;
            e.Against = roll.TargetAC;
        }

        // The attack roll's line in the game's log, under the same conditions as there.
        private static void ExplainRoll(ActionFact e, RuleAttackRoll roll)
        {
            if (roll == null || roll.IsFake || roll.AutoHit) return;
            if (roll.Result == AttackResult.Parried) e.Explain(() => roll.ParryLogEntry ?? GameLogStrings.Instance.Attack.GetParryData(roll));
            else e.Explain(() => roll.AttackLogEntry ?? GameLogStrings.Instance.Attack.GetData(roll));
        }

        private static bool HasSneak(RuleDealDamage damage)
        {
            if (damage.ResultList == null) return false;
            foreach (var part in damage.ResultList)
                if (part.Source != null && part.Source.Sneak) return true;
            return false;
        }

        // ---- weapon attacks ----

        // What has been said about an attack so far (it can resolve more than once: two arrows).
        private sealed class Told { public bool Damaged, Outcome; }
        private readonly ConditionalWeakTable<RuleAttackWithWeapon, Told> _attacks = new ConditionalWeakTable<RuleAttackWithWeapon, Told>();

        private static void Describe(DamageFact e, RuleAttackWithWeapon attack)
        {
            e.Opportunity = attack.IsAttackOfOpportunity;
            try { e.Weapon = attack.Weapon?.Name; } catch { }
        }

        // An attack whose result is in without any damage: a miss, or a hit that deals none.
        private void RaiseOutcome(RuleAttackWithWeapon attack)
        {
            var roll = attack.AttackRoll;
            if (roll == null || roll.IsFake || attack.Target == null || Suppressed(attack)) return;
            var told = _attacks.GetOrCreateValue(attack);
            if (told.Damaged || told.Outcome) return;
            told.Outcome = true;
            var e = new DamageFact(roll.IsHit ? "attack" : "attack_miss", attack.Target, attack.Initiator, 0, null) { RaisedAt = Now };
            Describe(e, attack);
            NoteRoll(e, roll);
            ExplainRoll(e, roll);
            if (roll.IsHit) { e.NoAmount = true; e.Critical = roll.IsCriticalConfirmed; }
            else Miss(e, roll);
            Actions.Damage(e, null, attack, null, null, Now);
        }

        private static void Miss(DamageFact e, RuleAttackRoll roll)
        {
            e.Missed = true;
            try
            {
                var texts = UIStrings.Instance.CombatTexts;
                switch (roll.Result)
                {
                    case AttackResult.MirrorImage: e.Reason = texts.MirrorImage; e.NotableReason = true; break;
                    case AttackResult.Concealment: e.Reason = texts.Concealment; e.NotableReason = true; break;
                    case AttackResult.Parried: e.Reason = texts.Parried; e.NotableReason = true; break;
                    case AttackResult.ArmorAC: e.Reason = Loc.T("event.miss.armor"); break;
                    case AttackResult.ShieldAC: e.Reason = Loc.T("event.miss.shield"); break;
                    case AttackResult.DodgeAC: e.Reason = Loc.T("event.miss.dodge"); break;
                }
            }
            catch (Exception ex) { Main.Log?.Warning("[events] miss reason: " + ex.Message); }
        }

        // A spell that rolls to hit (a ray, a touch). A hit speaks through its damage; a miss has
        // nothing else to show for it.
        public void OnEventAboutToTrigger(RuleAttackRoll roll) { }

        public void OnEventDidTrigger(RuleAttackRoll roll)
        {
            try
            {
                if (roll == null || roll.IsFake || roll.IsHit || roll.RuleAttackWithWeapon != null || Suppressed(roll)) return;
                var from = From(roll.Reason?.Context, null);
                if (from.Cast == null || from.Cast.ForceAlwaysHit) return;
                var e = new DamageFact("spell_miss", roll.Target, from.Actor, 0, from.Label) { RaisedAt = Now };
                Miss(e, roll);
                NoteRoll(e, roll);
                ExplainRoll(e, roll);
                e.SourceTooltip = from.Tooltip;
                Actions.Damage(e, null, null, from.Cast, null, Now);
            }
            catch (Exception ex) { Main.Log?.Error("[events] attack roll: " + ex); }
        }

        public void OnEventAboutToTrigger(RuleAttackWithWeapon attack)
        {
            try
            {
                if (attack == null || Suppressed(attack)) return;
                // Only the attacks of a real full attack share a total; a lone attack speaks for itself.
                UnitAttack command = attack.AttacksCount > 1 ? CommandOf(attack) : null;
                if (command != null && !command.IsAttackFull) command = null;
                Actions.SwingStarted(attack, command, attack.Target, CurrentFullAttackMode(), Now);
            }
            catch (Exception ex) { Main.Log?.Error("[events] attack start: " + ex); }
        }

        public void OnEventDidTrigger(RuleAttackWithWeapon attack) { }

        public void OnEventAboutToTrigger(RuleAttackWithWeaponResolve resolve) { }

        public void OnEventDidTrigger(RuleAttackWithWeaponResolve resolve)
        {
            try
            {
                if (resolve?.AttackWithWeapon == null) return;
                RaiseOutcome(resolve.AttackWithWeapon); // before the swing is closed, so it is part of it
                Actions.SwingResolved(resolve.AttackWithWeapon, Now);
            }
            catch (Exception ex) { Main.Log?.Error("[events] attack resolve: " + ex); }
        }

        public void HandleUnitCommandDidEnd(UnitCommand command)
        {
            if (command is UnitAttack) Actions.CommandEnded(command);
            else if (command is UnitUseAbility) CastCommandEnded((UnitUseAbility)command);
        }

        // The command an attack belongs to. Readable only now: the command's "last attack" moves on
        // to the next swing before a ranged attack's arrow lands.
        private static UnitAttack CommandOf(RuleAttackWithWeapon attack)
        {
            var unit = attack.Initiator;
            if (unit == null) return null;
            foreach (var command in unit.Commands.Raw)
            {
                var unitAttack = command as UnitAttack;
                if (unitAttack != null && ReferenceEquals(unitAttack.LastAttackRule, attack)) return unitAttack;
            }
            return null;
        }

        internal static FullAttackMode CurrentFullAttackMode()
        {
            switch (EventSettings.FullAttack(EventsSystem.Current?.Tree, EventSettings.CurrentState()))
            {
                case "each": return Grouping.FullAttackMode.Each;
                case "each_total": return Grouping.FullAttackMode.EachThenTotal;
                default: return Grouping.FullAttackMode.Total;
            }
        }

        // ---- spells and abilities ----

        public void HandleExecutionProcessStart(AbilityExecutionContext context)
        {
            if (context != null) Actions.CastStarted(context, Now);
        }

        public void HandleExecutionProcessEnd(AbilityExecutionContext context)
        {
            if (context != null) Actions.CastEnded(context);
        }

        // ---- life ----

        public void HandleUnitLifeStateChanged(UnitEntityData unit, UnitLifeState prevLifeState)
        {
            try
            {
                if (unit == null || Suppressed()) return;
                var now = unit.Descriptor.State.LifeState;
                object cause = unit.LastHandledDamage;
                if (cause != null && (_frame != Time.frameCount || !_frameDamage.Contains(cause))) cause = null;
                var e = new LifeFact(unit, prevLifeState) { RaisedAt = Now };
                Actions.Life(e, unit, cause, now != UnitLifeState.Conscious, Now);
            }
            catch (Exception ex) { Main.Log?.Error("[events] life: " + ex); }
        }
    }
}
