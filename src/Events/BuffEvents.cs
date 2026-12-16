using Kingmaker.EntitySystem.Entities; // UnitEntityData
using Kingmaker.UnitLogic.Buffs;        // Buff

namespace WrathAccess.Events
{
    /// <summary>A unit lost a buff/debuff (game's IUnitBuffHandler). Sourced (the buff's owner).</summary>
    [EventSettings("Condition lost", "conditions", EventSources.All)]
    internal sealed class BuffLostEvent : ModEvent
    {
        private readonly Buff _buff;
        private readonly UnitEntityData _unit; // kept apart: a removed buff can have no owner any more
        public BuffLostEvent(Buff buff, UnitEntityData unit) { _buff = buff; _unit = unit; }
        public override UnitEntityData Unit => _unit;
        public override Message GetMessage()
            => Message.Localized("ui", "event.buff_lost", new { name = _unit?.CharacterName, buff = _buff?.Name });
    }
}
