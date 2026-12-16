using Kingmaker.EntitySystem.Entities; // UnitEntityData

namespace WrathAccess.Events
{
    /// <summary>
    /// One thing an action (an attack, a spell, a lasting effect) did to one creature. Always ABOUT
    /// its target: the target decides the voice, the position, the distance and whose settings apply.
    /// Facts are collected into actions (<see cref="Grouping.ActionGrouper{TFact}"/>) and rendered
    /// together by <see cref="ActionRenderer"/>.
    /// </summary>
    internal abstract class ActionFact : ModEvent
    {
        private readonly EventType _type;

        public readonly UnitEntityData Target;
        /// <summary>The attacker, or the caster of the spell or effect; null when nobody did it.</summary>
        public readonly UnitEntityData Actor;
        /// <summary>The spell, ability or effect, in the game's own words; null for a weapon attack
        /// and for something with no known cause.</summary>
        public readonly string Label;

        /// <summary>The roll behind it and what it had to reach (an attack roll against armor class, a
        /// save against its difficulty); spoken at the full detail level. Null = there was none.</summary>
        public int? Rolled;
        public int Against;

        /// <summary>The spell or ability behind it, as the game describes it.</summary>
        internal System.Func<Owlcat.Runtime.UI.Tooltips.TooltipBaseTemplate> SourceTooltip;

        /// <summary>It turned out not to have happened (see <see cref="EffectKind.Gained"/>).</summary>
        public bool Cancelled;

        /// <summary>When a line is made of several kinds of fact, the lowest rank names the line: its
        /// event type decides the voice, the priority and the detail.</summary>
        public abstract int Rank { get; }

        protected ActionFact(string typeId, UnitEntityData target, UnitEntityData actor, string label)
        {
            _type = EventTypes.Get(typeId);
            Target = target; Actor = actor; Label = label;
        }

        public override EventType Type => Cancelled ? null : _type;
        public override UnitEntityData Unit => Target;
    }

    internal enum EffectKind
    {
        /// <summary>Hit points restored (Amount).</summary>
        Healed,
        /// <summary>Ability score damage or drain (Amount, What = the ability).</summary>
        StatDamage, StatDrain,
        /// <summary>Ability score damage or drain restored.</summary>
        StatDamageHealed, StatDrainHealed,
        /// <summary>Negative levels (Amount), and their removal.</summary>
        EnergyDrain, EnergyHealed,
        /// <summary>A condition or buff (What = its name). Whether it is NEW is only known at the end
        /// of the frame, so one that was merely refreshed is cancelled then.</summary>
        Gained,
        /// <summary>Immune; What = to what, null = to the thing the line is already about.</summary>
        Immune,
        /// <summary>Spell resistance stopped it; or did not (a roll, only worth hearing as one).</summary>
        Resisted, Penetrated,
        /// <summary>A saving throw (What = which one).</summary>
        Saved, FailedSave,
        /// <summary>Avoided entirely (Evasion).</summary>
        Evaded,
        /// <summary>A combat maneuver (What = which one: a trip, a disarm).</summary>
        Maneuver, FailedManeuver,
    }

    /// <summary>Everything an action does to a creature apart from damage.</summary>
    internal sealed class EffectFact : ActionFact
    {
        public readonly EffectKind Kind;
        public readonly int Amount;
        public readonly string What;
        /// <summary>Why a maneuver came to nothing, when it was not the roll.</summary>
        public string Reason;

        public EffectFact(EffectKind kind, UnitEntityData target, UnitEntityData actor, string label, int amount = 0, string what = null)
            : base(TypeOf(kind), target, actor, label)
        { Kind = kind; Amount = amount; What = what; }

        private static string TypeOf(EffectKind kind)
        {
            switch (kind)
            {
                case EffectKind.Healed: return "heal";
                case EffectKind.StatDamage: case EffectKind.StatDrain: return "stat_damage";
                case EffectKind.StatDamageHealed: case EffectKind.StatDrainHealed: return "stat_healed";
                case EffectKind.EnergyDrain: return "energy_drain";
                case EffectKind.EnergyHealed: return "energy_healed";
                case EffectKind.Gained: return "buff_gained";
                case EffectKind.Immune: return "immunity";
                case EffectKind.Resisted: case EffectKind.Penetrated: return "spell_resistance";
                case EffectKind.Maneuver: case EffectKind.FailedManeuver: return "maneuver";
                default: return "save";
            }
        }

        public override int Rank
        {
            get
            {
                switch (Kind)
                {
                    case EffectKind.Healed: case EffectKind.Maneuver: case EffectKind.FailedManeuver: return 1;
                    case EffectKind.StatDamage: case EffectKind.StatDrain: return 2;
                    case EffectKind.EnergyDrain: return 3;
                    case EffectKind.Gained: return 4;
                    case EffectKind.StatDamageHealed: case EffectKind.StatDrainHealed: return 5;
                    case EffectKind.EnergyHealed: return 6;
                    case EffectKind.Immune: return 8;
                    case EffectKind.Resisted: case EffectKind.Penetrated: return 9;
                    default: return 10;
                }
            }
        }

        public override Message GetMessage() => null; // always spoken as part of an action
    }

    /// <summary>
    /// A spell being cast, or an ability or item being used. ABOUT the caster, unlike what it then
    /// does. Spoken when the casting begins or when it goes off, as the player chose
    /// (<see cref="EventSettings.CastWhen"/>); failing and being interrupted are an event of their own.
    /// </summary>
    internal sealed class CastFact : ModEvent
    {
        public enum Stage { Cast, Failed, Interrupted }

        private readonly EventType _type;
        private readonly UnitEntityData _caster, _target;
        private readonly string _ability;
        private readonly Stage _stage;
        private readonly bool _spell, _self;

        public CastFact(Stage stage, UnitEntityData caster, string ability, bool spell, UnitEntityData target)
        {
            _type = EventTypes.Get(stage == Stage.Cast ? "cast" : "cast_failed");
            _stage = stage; _caster = caster; _ability = ability; _spell = spell;
            _self = caster != null && target == caster && caster.IsPlayerFaction;
            // Who an opponent is aiming at is not shown until the spell lands.
            _target = target != null && target != caster && caster != null && caster.IsPlayerFaction ? target : null;
        }

        /// <summary>Does this line already say the ability was used on this creature? Named as the
        /// target, or a party member using it on themselves (which names nobody).</summary>
        public bool Tells(UnitEntityData unit)
            => unit != null && (_target != null ? _target == unit : _self && unit == _caster);

        public override EventType Type => _type;
        public override UnitEntityData Unit => _caster;

        public override Message GetMessage()
        {
            string key = _stage == Stage.Failed ? "event.cast.failed"
                : _stage == Stage.Interrupted ? "event.cast.interrupted"
                : (_spell ? "event.cast.spell" : "event.cast.use") + (_target != null ? ".on" : "");
            return Message.Localized("ui", key, new { caster = _caster?.CharacterName, ability = _ability, target = _target?.CharacterName });
        }
    }
}
