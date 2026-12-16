#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using Kingmaker;
using Kingmaker.Controllers.Projectiles;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.PubSubSystem;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules;
using Kingmaker.RuleSystem.Rules.Abilities;
using Kingmaker.RuleSystem.Rules.Damage;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.UnitLogic.Buffs;
using Kingmaker.UnitLogic.Commands;
using Kingmaker.UnitLogic.Commands.Base;
using Kingmaker.UnitLogic.Mechanics;
using Kingmaker.UnitLogic.Parts;
using Kingmaker.Utility;
using UnityEngine;

namespace WrathAccess.Dev
{
    /// <summary>
    /// PHASE 0 of the events redesign (docs/design/events-system.md): a developer-only tracer that
    /// writes down, in order, everything the game reports while something happens — every rule with
    /// its nesting, the cast / command / life-state / area notifications, and pit states — together
    /// with the grouping keys the design proposes to use. It speaks nothing and changes nothing; the
    /// trace file is read afterwards to check the design's assumptions against what the game really
    /// does (is a death inside the damage? do a Fireball's targets share one key? when does the
    /// "finished" signal arrive?).
    ///
    /// One line per notification:
    /// <code>
    ///   f=1234 +0.016   &gt;RuleAttackWithWeapon init=Seelah tgt=Ghoul atk=A3 cmd=K2 full 1/3
    ///   f=1234 +0.016     &gt;RuleAttackRoll ...
    ///   f=1234 +0.016     &lt;RuleAttackRoll d20=14 total=22 ac=17 Hit
    ///   f=1234 +0.016   &lt;RuleAttackWithWeapon  ROOT-END
    ///   f=1234 +0.016 # LIFE Ghoul Conscious -> Dead  last-damage=R17 by Seelah atk=A3 (same frame)
    /// </code>
    /// "&gt;" a rule is about to run, "&lt;" it has run; indent = depth on the rule stack; "#" a
    /// notification that is not a rule. Ids (R, A, C, K, B, E) number objects in the order they are
    /// first seen, so the same id on two lines means the same object.
    ///
    /// Driven from the dev server: POST /trace on | off | mark:text ; GET /trace = status and path.
    /// </summary>
    internal sealed class EventTracer :
        IRulebookEventAboutToTriggerHook, IRulebookEventDidTriggerHook,
        IAbilityExecutionProcessHandler, IApplyAbilityEffectHandler,
        IUnitCommandStartHandler, IUnitCommandActHandler, IUnitCommandEndHandler,
        IUnitLifeStateChanged, IUnitHandler, IAttackOfOpportunityHandler, IUnitEvasionHandler,
        IPartyCombatHandler, ITurnBasedModeHandler, IAreaEffectHandler, IAreaEffectEnterHandler,
        IUnitBuffHandler, IGlobalSubscriber
    {
        private static EventTracer _instance;
        private static readonly List<string> _lines = new List<string>(1024);
        private static string _path;
        private static float _startTime;
        private static int _written;

        /// <summary>Include the pure bookkeeping rules (single dice, stat calculations)? Off by
        /// default: they are most of the volume and never a grouping question.</summary>
        public static bool Verbose;

        public static bool Running => _instance != null;
        public static string Path => _path;

        public static string Start()
        {
            if (_instance != null) return "already tracing to " + _path;
            string dir = System.IO.Path.Combine(Application.persistentDataPath, "WrathAccess", "traces");
            Directory.CreateDirectory(dir);
            _path = System.IO.Path.Combine(dir, "events-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
            _lines.Clear();
            _ids.Clear();
            _counters.Clear();
            _ruleFrame.Clear();
            _pit.Clear();
            _written = 0;
            _startTime = Time.realtimeSinceStartup;
            _instance = new EventTracer();
            EventBus.Subscribe(_instance);
            Note("TRACE START  mode=" + Game.Instance.CurrentMode + " combat=" + (Game.Instance.Player?.IsInCombat ?? false)
                 + " turnbased=" + IsTurnBased());
            return "tracing to " + _path;
        }

        public static string Stop()
        {
            if (_instance == null) return "not tracing";
            Note("TRACE STOP");
            EventBus.Unsubscribe(_instance);
            _instance = null;
            Flush();
            return "stopped; " + _written + " lines in " + _path;
        }

        public static string Mark(string text)
        {
            if (_instance == null) return "not tracing";
            Note("MARK " + text);
            return "marked";
        }

        public static string Status()
            => (_instance != null ? "tracing" : "idle") + "; " + (_written + _lines.Count) + " lines; " + (_path ?? "(no file yet)");

        /// <summary>Once a frame from the module: pit states (nothing reports them) and the file write.</summary>
        public static void Tick()
        {
            if (_instance == null) return;
            try { WatchPits(); } catch (Exception e) { Note("pit watch failed: " + e.Message); }
            if (_lines.Count > 0 && Time.frameCount % 30 == 0) Flush();
        }

        private static void Flush()
        {
            if (_lines.Count == 0 || _path == null) return;
            try
            {
                File.AppendAllLines(_path, _lines);
                _written += _lines.Count;
            }
            catch (Exception e) { Main.Log?.Error("[trace] write: " + e.Message); }
            _lines.Clear();
        }

        // ---- ids: number objects in the order first seen ----

        private sealed class RefComparer : IEqualityComparer<object>
        {
            bool IEqualityComparer<object>.Equals(object a, object b) => ReferenceEquals(a, b);
            int IEqualityComparer<object>.GetHashCode(object o) => RuntimeHelpers.GetHashCode(o);
        }

        private static readonly Dictionary<object, string> _ids = new Dictionary<object, string>(new RefComparer());
        private static readonly Dictionary<char, int> _counters = new Dictionary<char, int>();
        private static readonly Dictionary<object, int> _ruleFrame = new Dictionary<object, int>(new RefComparer());

        private static string Id(char prefix, object o)
        {
            if (o == null) return null;
            string id;
            if (_ids.TryGetValue(o, out id)) return id;
            int n;
            _counters.TryGetValue(prefix, out n);
            _counters[prefix] = ++n;
            id = prefix + n.ToString();
            _ids[o] = id;
            return id;
        }

        private static string Name(UnitEntityData u)
        {
            if (u == null) return "-";
            try { return u.CharacterName + (u.IsPlayerFaction ? "" : "~" + Id('U', u)); }
            catch { return "?"; }
        }

        private static bool IsTurnBased()
        {
            try { return global::TurnBased.Controllers.CombatController.IsInTurnBasedCombat(); }
            catch { return false; }
        }

        private static void Note(string text, int depth = 0)
        {
            var sb = new StringBuilder(96);
            sb.Append("f=").Append(Time.frameCount).Append(" +").Append((Time.realtimeSinceStartup - _startTime).ToString("0.000")).Append(' ');
            sb.Append(' ', Math.Max(0, depth) * 2).Append(text);
            _lines.Add(sb.ToString());
        }

        // =====================================================================================
        // Rules
        // =====================================================================================

        private static bool Bookkeeping(RulebookEvent rule)
        {
            string n = rule.GetType().Name;
            return n == "RuleRollD20" || n == "RuleRollDice" || n.StartsWith("RuleCalculate", StringComparison.Ordinal)
                   || n == "RulePrepareDamage";
        }

        private static int Depth()
        {
            try { return Math.Max(0, Rulebook.CurrentContext.StackSize - 1); }
            catch { return 0; }
        }

        public void OnBeforeEventAboutToTrigger(RulebookEvent rule)
        {
            try
            {
                _ruleFrame[rule] = Time.frameCount;
                if (!Verbose && Bookkeeping(rule)) return;
                Note(">" + rule.GetType().Name + " " + Id('R', rule) + Who(rule) + Keys(rule) + Before(rule), Depth());
            }
            catch (Exception e) { Note("! before " + rule.GetType().Name + ": " + e.Message); }
        }

        public void OnAfterEventDidTrigger(RulebookEvent rule)
        {
            try
            {
                if (!Verbose && Bookkeeping(rule)) return;
                int depth = Depth();
                // The hooks run last for a rule: when nothing is above it on the stack, everything
                // nested in it has finished. (Rules sent through a saved context also read as
                // depth 0 while really running inside something else; "saved" below flags those.)
                string end = depth == 0 ? "  ROOT-END" : "";
                Note("<" + rule.GetType().Name + " " + Id('R', rule) + After(rule) + end, depth);
            }
            catch (Exception e) { Note("! after " + rule.GetType().Name + ": " + e.Message); }
        }

        private static string Who(RulebookEvent rule)
        {
            string s = " init=" + Name(rule.Initiator);
            var targeted = rule as RulebookTargetEvent;
            if (targeted != null) s += " tgt=" + Name(targeted.Target);
            return s;
        }

        /// <summary>The grouping keys the design proposes: which cast, attack, command, buff or area
        /// this rule belongs to. The point of the trace is to see whether these are present,
        /// distinct and shared as the plan assumes.</summary>
        private static string Keys(RulebookEvent rule)
        {
            var sb = new StringBuilder();
            try
            {
                MechanicsContext context = null;
                var cast = rule as RuleCastSpell;
                var resistance = rule as RuleSpellResistanceCheck;
                var apply = rule as RuleApplySpell;
                if (cast != null) context = cast.Context;
                else if (resistance != null) context = resistance.Context;
                else if (apply != null) context = apply.Context;
                else context = rule.Reason?.Context;

                if (context != null)
                {
                    var execution = context as AbilityExecutionContext ?? context.SourceAbilityContext;
                    if (execution != null) sb.Append(" cast=").Append(Id('C', execution));
                    else sb.Append(" ctx=").Append(Id('X', context));
                    if (execution != null && !ReferenceEquals(execution, context)) sb.Append("(via ").Append(Id('X', context)).Append(')');
                }
                var fact = rule.Reason?.Fact;
                if (fact != null) sb.Append(" fact=").Append(Id('B', fact)).Append(':').Append(fact.Blueprint != null ? fact.Blueprint.name : "?");

                RuleAttackWithWeapon attack = rule as RuleAttackWithWeapon;
                var roll = rule as RuleAttackRoll;
                var damage = rule as RuleDealDamage;
                var resolve = rule as RuleAttackWithWeaponResolve;
                if (roll != null) attack = roll.RuleAttackWithWeapon;
                else if (damage != null) attack = damage.AttackRoll?.RuleAttackWithWeapon;
                else if (resolve != null) attack = resolve.AttackWithWeapon;
                if (attack != null)
                {
                    sb.Append(" atk=").Append(Id('A', attack));
                    var command = CommandOf(attack);
                    if (command != null) sb.Append(" cmd=").Append(Id('K', command));
                }
                if (damage != null)
                {
                    if (damage.IsDot) sb.Append(" dot");
                    if (damage.SourceArea != null) sb.Append(" area=").Append(damage.SourceArea.name);
                    if (damage.SourceAbility != null) sb.Append(" ability=").Append(damage.SourceAbility.name);
                }
                // A rule that is at the bottom of the stack while another rule is plainly running
                // came through a saved context (a cast, a projectile): its stack is not the live one.
                if (Rulebook.CurrentContext.StackSize == 1 && _liveDepth > 0) sb.Append(" saved-context");
            }
            catch (Exception e) { sb.Append(" keys!").Append(e.Message); }
            return sb.ToString();
        }

        // How many rules WE have seen start and not finish: an independent count of real nesting,
        // to compare with what the stack claims.
        private static int _liveDepth;

        private static UnitCommand CommandOf(RuleAttackWithWeapon attack)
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

        private static string Before(RulebookEvent rule)
        {
            _liveDepth++;
            var attack = rule as RuleAttackWithWeapon;
            if (attack != null)
                return (attack.IsFullAttack ? " full " : " single ") + (attack.AttackNumber + 1) + "/" + attack.AttacksCount
                       + (attack.IsAttackOfOpportunity ? " OPPORTUNITY" : "") + (attack.IsCharge ? " charge" : "")
                       + (attack.Weapon != null && attack.Weapon.Blueprint.IsRanged ? " ranged" : " melee");
            var cast = rule as RuleCastSpell;
            if (cast != null) return " spell=" + (cast.Spell?.Blueprint != null ? cast.Spell.Blueprint.name : "?");
            var save = rule as RuleSavingThrow;
            if (save != null) return " " + save.Type;
            return "";
        }

        private static string After(RulebookEvent rule)
        {
            _liveDepth = Math.Max(0, _liveDepth - 1);
            var roll = rule as RuleAttackRoll;
            if (roll != null)
                return " d20=" + (roll.D20 != null ? ((int)roll.D20).ToString() : "?") + " total=" + roll.Roll + " ac=" + roll.TargetAC + " " + roll.Result
                       + (roll.IsCriticalConfirmed ? " CRIT" : "");
            var attack = rule as RuleAttackWithWeapon;
            if (attack != null)
                return " resolves=" + attack.ResolveRules.Count + " meleeDamage=" + (attack.MeleeDamage != null ? Id('R', attack.MeleeDamage) : "none");
            var damage = rule as RuleDealDamage;
            if (damage != null) return " dmg=" + damage.Result + " hpLeft=" + (damage.Target != null ? damage.Target.HPLeft.ToString() : "?");
            var heal = rule as RuleHealDamage;
            if (heal != null) return " healed=" + heal.Value;
            var save = rule as RuleSavingThrow;
            if (save != null) return " dc=" + save.DifficultyClass + (save.IsPassed ? " PASSED" : " failed");
            var resistance = rule as RuleSpellResistanceCheck;
            if (resistance != null) return resistance.IsSpellResisted ? " RESISTED" : " not resisted";
            var cast = rule as RuleCastSpell;
            if (cast != null) return cast.Success ? " ok" : " FAILED";
            var skill = rule as RuleSkillCheck;
            if (skill != null) return " " + skill.StatType + " dc=" + skill.DC + (skill.Success ? " PASSED" : " failed");
            return "";
        }

        // =====================================================================================
        // Casts
        // =====================================================================================

        public void HandleExecutionProcessStart(AbilityExecutionContext context)
            => Note("# CAST-START " + Id('C', context) + " " + Spell(context) + " by " + Name(context.MaybeCaster));

        public void HandleExecutionProcessEnd(AbilityExecutionContext context)
            => Note("# CAST-END " + Id('C', context) + " " + Spell(context));

        public void OnAbilityEffectApplied(AbilityExecutionContext context)
            => Note("# cast-effect-applied " + Id('C', context) + " (fires before spread targets resolve)");

        public void OnTryToApplyAbilityEffect(AbilityExecutionContext context, TargetWrapper target)
            => Note("# target-begin " + Id('C', context) + " " + Name(target?.Unit));

        public void OnAbilityEffectAppliedToTarget(AbilityExecutionContext context, TargetWrapper target)
            => Note("# target-end " + Id('C', context) + " " + Name(target?.Unit));

        private static string Spell(AbilityExecutionContext context)
        {
            try { return context.AbilityBlueprint != null ? context.AbilityBlueprint.name : "?"; }
            catch { return "?"; }
        }

        public void HandleEffectEvaded(UnitEntityData unit, MechanicsContext context)
        {
            var execution = context as AbilityExecutionContext ?? context?.SourceAbilityContext;
            Note("# EVADED " + Name(unit) + (execution != null ? " cast=" + Id('C', execution) : ""));
        }

        // =====================================================================================
        // Commands (the moment something BEGINS, and the bracket around a full attack)
        // =====================================================================================

        private static string Describe(UnitCommand command)
        {
            string s = command.GetType().Name + " " + Id('K', command) + " by " + Name(command.Executor);
            var use = command as UnitUseAbility;
            if (use != null) s += " ability=" + (use.Ability?.Blueprint != null ? use.Ability.Blueprint.name : "?") + " target=" + Name(use.Target?.Unit);
            var attack = command as UnitAttack;
            if (attack != null) s += " target=" + Name(attack.Target) + (attack.IsAttackFull ? " FULL" : "");
            return s;
        }

        private static bool Interesting(UnitCommand command)
            => command is UnitUseAbility || command is UnitAttack || command is UnitAttackOfOpportunity;

        public void HandleUnitCommandDidStart(UnitCommand command)
        {
            if (Interesting(command)) Note("# COMMAND-START " + Describe(command));
        }

        public void HandleUnitCommandDidAct(UnitCommand command)
        {
            if (Interesting(command)) Note("# command-act " + Id('K', command));
        }

        public void HandleUnitCommandDidEnd(UnitCommand command)
        {
            if (Interesting(command)) Note("# COMMAND-END " + Id('K', command) + " " + command.GetType().Name);
        }

        public void HandleAttackOfOpportunity(UnitEntityData attacker, UnitEntityData target)
            => Note("# OPPORTUNITY queued " + Name(attacker) + " -> " + Name(target));

        // =====================================================================================
        // Life state (the question the design turns on: where is this relative to the damage?)
        // =====================================================================================

        public void HandleUnitLifeStateChanged(UnitEntityData unit, UnitLifeState prevLifeState)
        {
            string s = "# LIFE " + Name(unit) + " " + prevLifeState + " -> " + unit.Descriptor.State.LifeState
                       + "  rule-stack=" + SafeStack();
            var last = unit.LastHandledDamage;
            if (last == null) s += "  last-damage=none";
            else
            {
                int frame;
                string when = _ruleFrame.TryGetValue(last, out frame)
                    ? (frame == Time.frameCount ? "same frame" : (Time.frameCount - frame) + " frames earlier")
                    : "not seen in this trace";
                s += "  last-damage=" + Id('R', last) + " by " + Name(last.Initiator) + " (" + when + ")" + Keys(last);
            }
            Note(s);
        }

        private static string SafeStack()
        {
            try { return Rulebook.CurrentContext.StackSize.ToString(); } catch { return "?"; }
        }

        public void HandleUnitDeath(UnitEntityData unit) => Note("# death-notification " + Name(unit));
        public void HandleUnitSpawned(UnitEntityData unit) { }
        public void HandleUnitDestroyed(UnitEntityData unit) { }

        // =====================================================================================
        // Combat flow, areas, buffs
        // =====================================================================================

        public void HandlePartyCombatStateChanged(bool inCombat) => Note("# COMBAT " + (inCombat ? "began" : "ended") + " turnbased=" + IsTurnBased());
        public void HandleSurpriseRoundStarted() => Note("# surprise round");
        public void HandleRoundStarted(int round) => Note("# ROUND " + round);
        public void HandleTurnStarted(UnitEntityData unit) => Note("# TURN " + Name(unit));
        public void HandleUnitControlChanged(UnitEntityData unit) { }
        public void HandleUnitNotSurprised(UnitEntityData unit, RuleSkillCheck perceptionCheck) { }

        public void HandleAreaEffectSpawned(AreaEffectEntityData entityData)
            => Note("# AREA appeared " + Id('E', entityData) + " " + (entityData.Blueprint != null ? entityData.Blueprint.name : "?"));

        public void HandleAreaEffectDestroyed(AreaEffectEntityData entityData)
            => Note("# AREA ended " + Id('E', entityData));

        public void HandleUnitEnterAreaEffect(AreaEffectEntityData effect, UnitEntityData unit, bool wasAffected)
            => Note("# AREA entered " + Id('E', effect) + " by " + Name(unit));

        public void HandleBuffDidAdded(Buff buff)
        {
            if (buff.Blueprint.IsHiddenInUI) return;
            var execution = buff.Context?.SourceAbilityContext;
            Note("# BUFF+ " + buff.Blueprint.name + " on " + Name(buff.Owner) + " " + Id('B', buff)
                 + (execution != null ? " cast=" + Id('C', execution) : "") + "  rule-stack=" + SafeStack());
        }

        public void HandleBuffDidRemoved(Buff buff)
        {
            if (buff.Blueprint.IsHiddenInUI) return;
            Note("# BUFF- " + buff.Blueprint.name + " on " + Name(buff.Owner) + " " + Id('B', buff));
        }

        // =====================================================================================
        // Pits: no notification exists, so compare each unit's state from frame to frame
        // =====================================================================================

        private static readonly Dictionary<UnitEntityData, UnitInPitState?> _pit = new Dictionary<UnitEntityData, UnitInPitState?>();

        private static void WatchPits()
        {
            var units = Game.Instance?.State?.Units;
            if (units == null) return;
            foreach (var unit in units)
            {
                var part = unit.Get<UnitPartInPit>();
                UnitInPitState? now = part != null ? part.State : (UnitInPitState?)null;
                UnitInPitState? before;
                _pit.TryGetValue(unit, out before);
                if (now == before) continue;
                _pit[unit] = now;
                Note("# PIT " + Name(unit) + " " + (before.HasValue ? before.Value.ToString() : "out") + " -> "
                     + (now.HasValue ? now.Value.ToString() : "out"));
            }
        }
    }
}
#endif
