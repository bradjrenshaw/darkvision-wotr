using System;
using System.Collections.Generic;
using Kingmaker.Blueprints.Facts;            // BlueprintUnitFact
using Kingmaker.Blueprints.Root;             // LocalizedTexts
using Kingmaker.Blueprints.Root.Strings;     // UIStrings
using Kingmaker.Blueprints.Root.Strings.GameLog; // GameLogStrings (the breakdown of a roll)
using Kingmaker.EntitySystem;                // EntityFact
using Kingmaker.EntitySystem.Entities;       // UnitEntityData
using Kingmaker.EntitySystem.Stats;          // StatType
using Kingmaker.PubSubSystem;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules;
using Kingmaker.RuleSystem.Rules.Abilities;  // RuleCastSpell
using Kingmaker.RuleSystem.Rules.Damage;     // RuleHealDamage
using Kingmaker.UI.Models.Log.CombatLog_ThreadSystem; // CombatLogMessage
using Kingmaker.UI.MVVM._VM.Tooltip.Templates; // TooltipTemplateAbility, TooltipTemplateBuff
using Kingmaker.UnitLogic.Abilities;         // AbilityData, AbilityExecutionContext
using Kingmaker.UnitLogic.Buffs;             // Buff
using Kingmaker.UnitLogic.Commands;          // UnitUseAbility
using Kingmaker.UnitLogic.Commands.Base;     // UnitCommand
using Kingmaker.UnitLogic.Mechanics;         // MechanicsContext
using Owlcat.Runtime.UI.Tooltips;            // TooltipBaseTemplate
using WrathAccess.Exploration.Overlays;

namespace WrathAccess.Events
{
    // What spells, abilities and lasting effects do apart from damage, and the casting itself. Like
    // damage, each of these names the cast it belongs to, so it joins that cast's line while the cast
    // is still delivering; afterwards (a pit, a poison) it is the effect's own line for that frame.
    internal sealed partial class CombatSource :
        IHealingHandler, IUnitEvasionHandler, IUILogCustomAbilityImmuneHandler, IUILogUseAbilityHandler, IUnitCommandStartHandler,
        IGlobalRulebookHandler<RuleSavingThrow>, IGlobalRulebookHandler<RuleSpellResistanceCheck>,
        IGlobalRulebookHandler<RuleDealStatDamage>, IGlobalRulebookHandler<RuleHealStatDamage>,
        IGlobalRulebookHandler<RuleDrainEnergy>, IGlobalRulebookHandler<RuleHealEnergyDrain>,
        IGlobalRulebookHandler<RuleCanApplyBuff>, IGlobalRulebookHandler<RuleCombatManeuver>, IGlobalRulebookHandler<RuleCastSpell>, IAreaHandler
    {
        // The history keeps its text, but lets go of the creatures and buffs of the area being left.
        public void OnAreaBeginUnloading() => EventHistory.Detach();
        public void OnAreaDidLoad() { }

        // ---- where something came from ----

        private struct Origin
        {
            /// <summary>The cast that is delivering it right now; null = no cast, or it is long over.</summary>
            public AbilityExecutionContext Cast;
            /// <summary>With no open cast: the lasting thing behind it (what groups one frame's worth).</summary>
            public object Effect;
            public UnitEntityData Actor;
            public string Label;
            /// <summary>The spell or ability, as the game describes it.</summary>
            public Func<TooltipBaseTemplate> Tooltip;
        }

        private static Origin From(MechanicsContext context, EntityFact fact)
        {
            var o = new Origin();
            var execution = context as AbilityExecutionContext ?? context?.SourceAbilityContext;
            if (execution != null && Actions.CastOpen(execution)) o.Cast = execution;
            else o.Effect = (object)execution ?? fact;
            o.Actor = execution?.MaybeCaster;
            try { o.Label = Named(execution?.AbilityBlueprint?.Name); } catch { }
            o.Tooltip = About(execution?.Ability);
            if (o.Label == null) try { o.Label = Named((fact?.Blueprint as BlueprintUnitFact)?.Name); } catch { }
            return o;
        }

        private static Func<TooltipBaseTemplate> About(AbilityData ability)
        {
            if (ability == null) return null;
            return () => new TooltipTemplateAbility(ability);
        }

        private static string Named(string name) => string.IsNullOrEmpty(name) ? null : name;

        private static EffectFact Effect(Origin from, EffectKind kind, UnitEntityData target, int amount = 0, string what = null,
            int? rolled = null, int against = 0, Func<CombatLogMessage> breakdown = null)
        {
            var e = new EffectFact(kind, target, from.Actor, from.Label, amount, what)
            { RaisedAt = Now, Rolled = rolled, Against = against, SourceTooltip = from.Tooltip };
            if (breakdown != null) e.Explain(breakdown);
            var attack = from.Cast == null ? AttackOn(target) : null;
            Actions.Damage(e, null, attack, from.Cast, from.Effect, Now);
            return e;
        }

        // The weapon attack on this creature that is being worked out right now: what its hit causes
        // (a poisoned blade's save, a rogue's injury) is part of the attack. The game runs those
        // effects at three different moments (the attack roll, the arrow landing, the end of the
        // attack), but always with the attack still on its stack of rules. What an attack does to
        // anyone else is not about its target, and stays a line of its own.
        private static RuleAttackWithWeapon AttackOn(UnitEntityData target)
        {
            RuleAttackWithWeapon attack = null;
            var stack = Rulebook.CurrentContext?.EventStack;
            if (stack == null) return null;
            foreach (var rule in stack) // outermost first: the last one found is the nearest
            {
                if (rule is RuleAttackWithWeapon whole) attack = whole;
                else if (rule is RuleAttackWithWeaponResolve resolve) attack = resolve.AttackWithWeapon;
                else if (rule is RuleAttackRoll roll) attack = roll.RuleAttackWithWeapon;
                else if (rule is RuleCastSpell) attack = null;
            }
            return attack != null && ReferenceEquals(attack.Target, target) ? attack : null;
        }

        private static string StatName(StatType stat)
        {
            try { return LocalizedTexts.Instance.Stats.GetText(stat); } catch { return stat.ToString(); }
        }

        // ---- healing, ability damage, negative levels ----

        // Value is what was actually restored (already limited to what was missing); healing that did
        // nothing is silent, as the game's own floating numbers are.
        public void HandleHealing(RuleHealDamage heal)
        {
            try
            {
                if (heal?.Target == null || heal.Value <= 0 || Suppressed(heal)) return;
                Effect(From(heal.Reason?.Context, heal.SourceFact ?? heal.Reason?.Fact), EffectKind.Healed, heal.Target, heal.Value,
                    breakdown: () => GameLogStrings.Instance.HealDamage.GetData(heal));
            }
            catch (Exception ex) { Main.Log?.Error("[events] healing: " + ex); }
        }

        public void OnEventAboutToTrigger(RuleDealStatDamage rule) { }
        public void OnEventDidTrigger(RuleDealStatDamage rule)
        {
            try
            {
                if (rule?.Target == null || Suppressed(rule)) return;
                var from = From(rule.Reason?.Context, rule.Reason?.Fact);
                if (rule.Immune) Effect(from, EffectKind.Immune, rule.Target);
                else if (rule.Result > 0)
                    Effect(from, rule.IsDrain ? EffectKind.StatDrain : EffectKind.StatDamage, rule.Target, rule.Result, StatName(rule.Stat.Type),
                        breakdown: () => (rule.IsDrain ? GameLogStrings.Instance.StatDrain : GameLogStrings.Instance.StatDamage).GetData(rule, rule.Stat.Type, rule.Result));
            }
            catch (Exception ex) { Main.Log?.Error("[events] ability damage: " + ex); }
        }

        public void OnEventAboutToTrigger(RuleHealStatDamage rule) { }
        public void OnEventDidTrigger(RuleHealStatDamage rule)
        {
            try
            {
                if (rule?.Target == null || Suppressed(rule)) return;
                var from = From(rule.Reason?.Context, rule.Reason?.Fact);
                if (rule.HealedDamage > 0) Effect(from, EffectKind.StatDamageHealed, rule.Target, rule.HealedDamage, StatName(rule.StatType));
                if (rule.HealedDrain > 0) Effect(from, EffectKind.StatDrainHealed, rule.Target, rule.HealedDrain, StatName(rule.StatType));
            }
            catch (Exception ex) { Main.Log?.Error("[events] ability damage healed: " + ex); }
        }

        public void OnEventAboutToTrigger(RuleDrainEnergy rule) { }
        public void OnEventDidTrigger(RuleDrainEnergy rule)
        {
            try
            {
                if (rule?.Target == null || Suppressed(rule)) return;
                var from = From(rule.ParentContext ?? rule.Reason?.Context, rule.Reason?.Fact);
                if (rule.TargetIsImmune) Effect(from, EffectKind.Immune, rule.Target);
                else if (rule.Result > 0) Effect(from, EffectKind.EnergyDrain, rule.Target, rule.Result);
            }
            catch (Exception ex) { Main.Log?.Error("[events] energy drain: " + ex); }
        }

        public void OnEventAboutToTrigger(RuleHealEnergyDrain rule) { }
        public void OnEventDidTrigger(RuleHealEnergyDrain rule)
        {
            try
            {
                if (rule?.Target == null || Suppressed(rule)) return;
                int healed = rule.TemporaryHealed + rule.PermanentHealed;
                if (healed > 0) Effect(From(rule.Reason?.Context, rule.Reason?.Fact), EffectKind.EnergyHealed, rule.Target, healed);
            }
            catch (Exception ex) { Main.Log?.Error("[events] energy drain healed: " + ex); }
        }

        // ---- saving throws, resistance, immunity ----

        public void OnEventAboutToTrigger(RuleSavingThrow save) { }
        public void OnEventDidTrigger(RuleSavingThrow save)
        {
            try
            {
                // The same two exceptions as the game's own log: no roll was made.
                if (save?.Initiator == null || save.WasAlreadyDead || save.AutoPass || Suppressed(save)) return;
                var from = From(save.Reason?.Context, save.Reason?.Fact);
                if (from.Label == null) try { from.Label = Named(save.Reason?.Name); } catch { } // a feature with no ability behind it
                Effect(from, save.IsPassed ? EffectKind.Saved : EffectKind.FailedSave,
                    save.Initiator, 0, StatName(RuleSavingThrow.GetStatFromSavingThrow(save.Type)), save.RollResult, save.DifficultyClass,
                    () => (save.IsPassed ? GameLogStrings.Instance.SavingThrowSuccess : GameLogStrings.Instance.SavingThrowFail).GetData(save));
            }
            catch (Exception ex) { Main.Log?.Error("[events] saving throw: " + ex); }
        }

        public void HandleEffectEvaded(UnitEntityData unit, MechanicsContext context)
        {
            try { if (unit != null && !Suppressed()) Effect(From(context, null), EffectKind.Evaded, unit); }
            catch (Exception ex) { Main.Log?.Error("[events] evasion: " + ex); }
        }

        public void OnEventAboutToTrigger(RuleSpellResistanceCheck check) { }
        public void OnEventDidTrigger(RuleSpellResistanceCheck check)
        {
            try
            {
                if (check?.Target == null || (!check.HasResistanceRoll && !check.TargetIsImmune) || Suppressed(check)) return;
                var from = From(check.Context, null);
                if (check.TargetIsImmune)
                {
                    if (check.IsSpellResisted) Effect(from, EffectKind.Immune, check.Target);
                    return;
                }
                int? rolled = check.RuleSkillCheck != null ? check.RuleSkillCheck.RollResult
                    : check.Roll != null ? (int)check.Roll + check.SpellPenetration : (int?)null;
                Effect(from, check.IsSpellResisted ? EffectKind.Resisted : EffectKind.Penetrated, check.Target, 0, null, rolled, check.SpellResistance);
            }
            catch (Exception ex) { Main.Log?.Error("[events] spell resistance: " + ex); }
        }

        // An ability that checks immunity by its own rules: named, with nothing linking it to a cast.
        public void HandleImmuneToAbility(AbilityData ability, UnitEntityData target)
        {
            try { if (target != null && !Suppressed()) Effect(new Origin { Label = Named(ability?.Name) }, EffectKind.Immune, target); }
            catch (Exception ex) { Main.Log?.Error("[events] ability immunity: " + ex); }
        }

        public void OnEventAboutToTrigger(RuleCanApplyBuff rule) { }
        public void OnEventDidTrigger(RuleCanApplyBuff rule)
        {
            try
            {
                if (rule?.Initiator == null || (!rule.Immunity && !rule.StoryModeImmunity) || Suppressed(rule)) return;
                string name = rule.Blueprint == null || rule.Blueprint.IsHiddenInUI ? null : Named(rule.Blueprint.Name);
                if (name == null) return;
                var from = From(rule.Context, null);
                Effect(from, EffectKind.Immune, rule.Initiator, 0, name == from.Label ? null : name);
            }
            catch (Exception ex) { Main.Log?.Error("[events] immunity: " + ex); }
        }

        // ---- combat maneuvers ----

        // A maneuver is an action of its own, or a free try after a hit (a wolf's bite trips): then it is
        // part of that attack's line.
        public void OnEventAboutToTrigger(RuleCombatManeuver rule) { }
        public void OnEventDidTrigger(RuleCombatManeuver rule)
        {
            try
            {
                if (rule?.Target == null || rule.Type == CombatManeuver.None || Suppressed(rule)) return;
                var from = From(rule.Reason?.Context, rule.Reason?.Fact);
                from.Actor = rule.Initiator;
                bool rolled = rule.InitiatorRoll != null;
                bool passed = rolled && rule.Success;
                var e = new EffectFact(passed ? EffectKind.Maneuver : EffectKind.FailedManeuver, rule.Target, from.Actor, from.Label, 0, ManeuverName(rule.Type))
                { RaisedAt = Now, Rolled = rolled ? rule.InitiatorCMValue : (int?)null, Against = rule.TargetCMD, SourceTooltip = from.Tooltip };
                e.Explain(() => GameLogStrings.Instance.CombatManeuver.GetData(rule));
                if (rule.CancellationReason == RuleCombatManeuver.RollCancellationReason.BecauseOfImmunity) e.Reason = Loc.T("event.item.immune");
                else if (rule.CancellationReason == RuleCombatManeuver.RollCancellationReason.ConcealmentFail) e.Reason = UIStrings.Instance.CombatTexts.Concealment;
                Actions.Damage(e, null, from.Cast == null ? AttackOn(rule.Target) : null, from.Cast, from.Effect, Now);
            }
            catch (Exception ex) { Main.Log?.Error("[events] maneuver: " + ex); }
        }

        // The game's name without what they all start with ("Combat Maneuver: Trip"); the dirty tricks
        // start with what they are.
        private static string ManeuverName(CombatManeuver type)
        {
            string name = LocalizedTexts.Instance.CombatManeuver.GetText(type) ?? type.ToString();
            int colon = name.IndexOfAny(new[] { ':', '\uFF1A' });
            if (colon < 0) return name;
            string rest = name.Substring(colon + 1).Trim();
            bool dirty = type == CombatManeuver.DirtyTrickBlind || type == CombatManeuver.DirtyTrickEntangle || type == CombatManeuver.DirtyTrickSickened;
            return rest.Length == 0 ? name : dirty ? name.Substring(0, colon).Trim() + " " + rest : rest;
        }

        // ---- conditions ----

        /// <summary>A buff was attached. While a cast or an attack is delivering it, it belongs to that line
        /// and must be handed over now; returns the fact, so it can be cancelled if the frame ends with
        /// nothing new (<see cref="EventBusAdapter"/> tells refreshes from real gains). Otherwise null:
        /// <see cref="ConditionGained"/> is called once it is known to be real.</summary>
        internal static EffectFact ConditionInAction(Buff buff, UnitEntityData unit)
        {
            var from = From(buff.Context, null);
            return from.Cast == null && AttackOn(unit) == null ? null : Gained(from, buff, unit);
        }

        /// <summary>A condition gained with no cast or attack under way: from a lasting effect (named, if it
        /// came from a spell or ability), a feature, an item.</summary>
        internal static void ConditionGained(Buff buff, UnitEntityData unit)
            => Gained(From(buff.Context, null), buff, unit);

        private static EffectFact Gained(Origin from, Buff buff, UnitEntityData unit)
        {
            var e = Effect(from, EffectKind.Gained, unit, 0, buff.Name);
            e.Tooltip = () => new TooltipTemplateBuff(buff);
            return e;
        }

        // ---- casting ----

        // Abilities being used right now, from the moment the caster begins.
        private sealed class Casting { public UnitUseAbility Command; public bool Told, WentOff; public float Started; }
        private readonly List<Casting> _castings = new List<Casting>();

        private static bool Worth(AbilityData ability)
            => ability?.Blueprint != null && !ability.Blueprint.DisableLog && Named(ability.Name) != null;

        private static CastFact RaiseCast(CastFact.Stage stage, AbilityData ability, UnitEntityData caster, UnitEntityData target)
        {
            string name = ability.SourceItem != null ? Named(ability.SourceItem.Name) ?? ability.Name : ability.Name;
            var fact = new CastFact(stage, caster, name, ability.Spellbook != null, target) { Tooltip = About(ability) };
            EventDispatcher.Raise(fact);
            return fact;
        }

        public void HandleUnitCommandDidStart(UnitCommand command)
        {
            try
            {
                var use = command as UnitUseAbility;
                if (use == null || use.DisableLog || use.Executor == null || !Worth(use.Ability) || Suppressed()) return;
                float now = Now;
                _castings.RemoveAll(c => now - c.Started > 60f); // a command that never reported its end
                var casting = new Casting { Command = use, Started = now };
                _castings.Add(casting);
                if (EventSettings.CastWhen(EventsSystem.Current?.Tree, EventSettings.CurrentState()) != "start") return;
                casting.Told = true;
                RaiseCast(CastFact.Stage.Cast, use.Ability, use.Executor, use.Target?.Unit);
            }
            catch (Exception ex) { Main.Log?.Error("[events] cast start: " + ex); }
        }

        public void OnEventAboutToTrigger(RuleCastSpell rule) { }
        public void OnEventDidTrigger(RuleCastSpell rule)
        {
            try
            {
                if (rule?.Spell == null) return;
                Casting casting = null;
                foreach (var c in _castings)
                    if (!c.WentOff && ReferenceEquals(c.Command.Ability, rule.Spell)) { casting = c; break; }
                if (casting != null) casting.WentOff = true;
                if (!Worth(rule.Spell) || Suppressed(rule)) return;

                bool failed = rule.IsSpellFailed || rule.IsArcaneSpellFailed || rule.IsUMDFailed || !rule.Success;
                if (failed) RaiseCast(CastFact.Stage.Failed, rule.Spell, rule.Initiator, null);
                else if (casting == null || !casting.Told)
                    EventDispatcher.CastAnnounced(rule.Context, RaiseCast(CastFact.Stage.Cast, rule.Spell, rule.Initiator, rule.SpellTarget?.Unit));
            }
            catch (Exception ex) { Main.Log?.Error("[events] cast: " + ex); }
        }

        // An ability spent without a command (a script using one on a character's behalf).
        public void HandleUseAbility(AbilityData ability, RuleCastSpell rule)
        {
            try { if (rule == null && Worth(ability) && !Suppressed()) RaiseCast(CastFact.Stage.Cast, ability, ability.Caster?.Unit, null); }
            catch (Exception ex) { Main.Log?.Error("[events] ability use: " + ex); }
        }

        private void CastCommandEnded(UnitUseAbility command)
        {
            for (int i = _castings.Count - 1; i >= 0; i--)
            {
                var c = _castings[i];
                if (!ReferenceEquals(c.Command, command)) continue;
                _castings.RemoveAt(i);
                if (!c.WentOff && !Suppressed()) RaiseCast(CastFact.Stage.Interrupted, command.Ability, command.Executor, null);
            }
        }
    }
}
