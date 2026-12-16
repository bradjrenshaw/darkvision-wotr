using Kingmaker.EntitySystem.Entities; // UnitEntityData
using Kingmaker.UnitLogic;              // UnitLifeState

namespace WrathAccess.Events
{
    /// <summary>
    /// What one blow did to one creature: damage the game applied, or an attack that missed. Which
    /// event type it is depends on where it came from: a weapon attack ("attack", "attack_miss"), a
    /// spell or ability still delivering its effects ("spell_result", "spell_miss"), or anything
    /// else ("damage": a lasting effect's tick, a trap, a fall).
    /// </summary>
    internal sealed class DamageFact : ActionFact
    {
        public readonly int Amount;

        // How the attack roll behind it went (weapon attacks, and spells that roll to hit).
        public bool Missed, Critical, Sneak;
        /// <summary>A hit that deals no damage by nature (a weapon with none): no amount to speak.</summary>
        public bool NoAmount;
        /// <summary>Made as an attack of opportunity.</summary>
        public bool Opportunity;
        /// <summary>What the attack was made with, in the game's words.</summary>
        public string Weapon;
        /// <summary>Why it missed. <see cref="NotableReason"/>: worth saying without being asked for
        /// detail (a mirror image was hit, the target was concealed or parried).</summary>
        public string Reason;
        public bool NotableReason;

        public DamageFact(string typeId, UnitEntityData target, UnitEntityData actor, int amount, string label)
            : base(typeId, target, actor, label)
        { Amount = amount; }

        public override int Rank => Missed ? 7 : 0;

        public override Message GetMessage()
            => Message.Localized("ui", "event.damage", new { name = Target?.CharacterName, amount = Amount });
    }

    internal enum LifeOutcome { None, Died, Unconscious, Recovered }

    /// <summary>
    /// A creature's life state changed. What it amounts to is judged when it is SPOKEN, from what the
    /// creature is by then: the game can flip a state twice in one frame (a companion "dies" and is
    /// put back at once by Death's Door, which the game announces itself with a bark), and that is
    /// no change at all.
    /// </summary>
    internal sealed class LifeFact : ModEvent
    {
        private readonly UnitEntityData _unit;
        private readonly UnitLifeState _before;
        private readonly LifeOutcome? _forced;

        public LifeFact(UnitEntityData unit, UnitLifeState before, LifeOutcome? forced = null)
        { _unit = unit; _before = before; _forced = forced; }

        public override UnitEntityData Unit => _unit;

        public LifeOutcome Outcome
        {
            get
            {
                if (_forced.HasValue) return _forced.Value;
                UnitLifeState now;
                try { now = _unit.Descriptor.State.LifeState; } catch { return LifeOutcome.None; }
                if (now == _before) return LifeOutcome.None;
                switch (now)
                {
                    case UnitLifeState.Dead: return LifeOutcome.Died;
                    case UnitLifeState.Unconscious: return _before == UnitLifeState.Conscious ? LifeOutcome.Unconscious : LifeOutcome.None;
                    default: return LifeOutcome.Recovered;
                }
            }
        }

        public override EventType Type
        {
            get
            {
                switch (Outcome)
                {
                    case LifeOutcome.Died: return EventTypes.Get("unit_death");
                    case LifeOutcome.Unconscious: return EventTypes.Get("unit_unconscious");
                    case LifeOutcome.Recovered: return EventTypes.Get("unit_recovered");
                    default: return null;
                }
            }
        }

        public override Message GetMessage()
        {
            string key;
            switch (Outcome)
            {
                case LifeOutcome.Died: key = "event.death"; break;
                case LifeOutcome.Unconscious: key = "event.unconscious"; break;
                case LifeOutcome.Recovered: key = "event.recovered"; break;
                default: return null;
            }
            return Message.Localized("ui", key, new { name = _unit?.CharacterName });
        }
    }
}
