using System.Collections.Generic; // List (convert submenu)
using Kingmaker;
using Kingmaker.Blueprints; // GetComponent extension for blueprints (ILineOfSightIgnore probe)
using Kingmaker.Controllers.Clicks.Handlers; // ClickWithSelectedAbilityHandler
using Kingmaker.EntitySystem.Entities; // UnitEntityData
using Kingmaker.UI.MVVM._VM.ActionBar; // ActionBarSlotVM
using Kingmaker.UI.UnitSettings; // MechanicActionBarSlot subtypes
using Kingmaker.UnitLogic.Abilities; // AbilityData
using Kingmaker.UnitLogic.Abilities.Blueprints; // AbilityTargetAnchor
using Kingmaker.UnitLogic.Commands; // UnitUseAbility
using Kingmaker.UnitLogic.Commands.Base; // UnitCommand (IsUnitCloseEnough)
using UnityEngine;

namespace WrathAccess.Exploration
{
    /// <summary>
    /// Targeting for action-bar abilities/spells. Activation puts the game into <c>PointerMode.Ability</c>
    /// via <see cref="ClickWithSelectedAbilityHandler.SetAbility"/>; committing routes through the handler's
    /// <c>OnClick</c>, so all of the game's validation, target restrictions, refusal messaging and the cast
    /// command are reused. <see cref="Active"/> is read live from the handler, so cancelling elsewhere
    /// (right-click, a mode switch) clears us too.
    ///
    /// Activation branches by ability kind: self/no-target casts immediately; a targeted spell/ability enters
    /// aim; a targeted activatable (e.g. Saddle Up) flips on and aims its <c>SelectTargetAbility</c> (which is
    /// what stops the activatable controller from reverting it); a plain toggle just flips.
    /// </summary>
    internal sealed class AbilityTargeting : ITargetingMode
    {
        private static ClickWithSelectedAbilityHandler Handler => Game.Instance?.SelectedAbilityHandler;

        public bool Active => Handler != null && Handler.SelectedAbility != null;

        public void Activate(ActionBarSlotVM vm)
        {
            var slot = vm?.MechanicActionBarSlot;
            if (slot == null) return;

            // Activatable toggle: just flip it. The game's ActivatableAbility.SetIsOn ENTERS AIM ITSELF for a
            // targeted toggle (Saddle Up) — it calls SelectedAbilityHandler.SetAbility(SelectTargetAbility.Data)
            // when IsWaitingForTarget. So we must NOT call SetAbility too: a second SetAbility with the same
            // ability toggles aim straight back off (that was the "targeting → off" bug). A plain toggle just
            // flips; the slot's on/off watcher announces the result (incl. "targeting").
            if (slot is MechanicActionBarSlotActivableAbility)
            {
                vm.OnMainClick();
                return;
            }

            var ability = AbilityOf(slot);
            if (ability == null)
            {
                // An item whose usable ability is a VARIANT CONTAINER (the Signet of House
                // Vespertilio: pick a skill): the item's own click casts the parent, a silent
                // no-op, and the sighted player has to use the arrow flyout. Offer the flyout.
                if (ItemHasVariants(slot) && OpenConvertMenu(slot)) return;
                // Other items / unknown kinds: the game's click. A scroll or wand that needs a target
                // enters aim in there, silently, so say so as a spell does (and when a second click on
                // the same item dropped the aim).
                var before = Handler?.SelectedAbility;
                vm.OnMainClick();
                var after = Handler?.SelectedAbility;
                if (after != null && after != before)
                    Tts.Speak(Loc.T("target.begin", new { name = slot.GetTitle() }), interrupt: true);
                else if (before != null && after == null)
                    Tts.Speak(Loc.T("target.cancelled"), interrupt: true);
                return;
            }

            // Variant containers (hexes like Evil Eye) and uncastable spells with conversions
            // (metamagic fallbacks): the game's own main click opens the convert FLYOUT instead of
            // casting — a variant parent's cast command is a silent no-op (the Evil Eye repro:
            // "casting on enemy", nothing happens). Mirror the flyout as a choice submenu; picking
            // an entry aims/casts THAT variant. Checked BEFORE IsPossibleActive, like the game does.
            if (WantsConvertMenu(slot, ability) && OpenConvertMenu(slot)) return;

            // Mirror MechanicActionBarSlotAbility.OnClick: a regular ability only aims/casts when it's actually
            // castable now. Otherwise route through OnMainClick — which plays the can't-use sound and raises
            // the game's reason (spoken by WarningReader) — instead of aiming/issuing a command the game won't
            // run (a dead, piling-up queue, e.g. Charge with no valid charge).
            if (!slot.IsPossibleActive())
            {
                // The invisible refusal reason for touch spells: the caster already HOLDS this spell's
                // charge (uses read fine, availability is false). Explain it, with the way out.
                var held = slot.Unit?.Get<Kingmaker.UnitLogic.Parts.UnitPartTouch>();
                if (held != null && held.Ability != null && held.Ability.StickyTouch?.Blueprint == ability.Blueprint)
                {
                    Tts.Speak(Loc.T("touch.holding_blocked",
                        new { name = slot.Unit.CharacterName, spell = held.Ability.Data.Name }), interrupt: true);
                    return;
                }
                vm.OnMainClick();
                return;
            }

            if (ability.TargetAnchor == AbilityTargetAnchor.Owner) { CastOnSelf(ability); return; } // self/no target
            Begin(ability, slot.GetTitle()); // targeted: enter aim; player picks via cursor (Enter) / scanner (I)
        }

        internal static AbilityData AbilityOf(MechanicActionBarSlot slot)
        {
            if (slot is MechanicActionBarSlotAbility a) return a.Ability;
            if (slot is MechanicActionBarSlotSpell s) return s.Spell;
            return null;
        }

        /// <summary>True when activating this slot FIRES on the spot with no further prompt: an
        /// owner-anchored ability that is castable now (the game casts it straight from the click),
        /// or a non-ability slot (potions and other items used on oneself, activatable toggles — routed
        /// to OnMainClick). Targeted abilities and items (scrolls, wands) enter aim, convert flyouts open a menu, uncastable ones only play the refusal —
        /// none of those need a confirmation step.</summary>
        internal static bool IsImmediate(MechanicActionBarSlot slot)
        {
            if (slot == null) return false;
            var ability = AbilityOf(slot);
            if (ability == null)
            {
                var used = (slot as MechanicActionBarSlotItem)?.Item?.Ability?.Data;
                return used == null || (used.TargetAnchor == AbilityTargetAnchor.Owner && !ItemHasVariants(slot));
            }
            if (WantsConvertMenu(slot, ability)) return false;
            if (!slot.IsPossibleActive()) return false;
            return ability.TargetAnchor == AbilityTargetAnchor.Owner;
        }

        /// <summary>The units an owner-anchored ability would affect if cast right now — the game's
        /// own per-unit oracle (<c>AbilityData.WouldCurrentlyTarget</c>, what lights the AoE decals
        /// on hover), over the visible living units of the area. Empty for a plain self-buff (no
        /// AoE radius provider → the oracle says no to everyone).</summary>
        internal static List<UnitEntityData> AffectedNow(AbilityData ability)
        {
            var hits = new List<UnitEntityData>();
            var caster = ability?.Caster?.Unit;
            var units = Game.Instance?.State?.Units;
            if (caster == null || units == null) return hits;
            foreach (var u in units)
            {
                if (u == null || !u.IsInGame || u.Descriptor.State.IsDead || !u.IsVisibleForPlayer) continue;
                if (ability.WouldCurrentlyTarget(caster.Position, u)) hits.Add(u);
            }
            return hits;
        }

        // A usable item slot whose ability blueprint has variants (the item click can't cast it).
        private static bool ItemHasVariants(MechanicActionBarSlot slot)
        {
            if (!(slot is MechanicActionBarSlotItem it)) return false;
            try { return it.Item?.Ability?.Blueprint != null && it.Item.Ability.Blueprint.HasVariants; }
            catch { return false; }
        }

        // The exact conditions ActionBarSlotVM.OnMainClick uses to open the flyout instead of casting.
        private static bool WantsConvertMenu(MechanicActionBarSlot slot, AbilityData ability)
        {
            if (slot is MechanicActionBarSlotMemorizedSpell) return !slot.IsPossibleActive();
            if (slot is MechanicActionBarSlotSpontaneousSpell sp) return sp.GetResource() > 0 && !slot.IsPossibleActive();
            if (slot is MechanicActionBarSlotAbility) return ability.Blueprint.HasVariants;
            return false;
        }

        // The game's flyout content, as a submenu: GetConvertedAbilityData → one mechanic slot per
        // variant/conversion. False when there's nothing to offer (callers fall through).
        private static bool OpenConvertMenu(MechanicActionBarSlot slot)
        {
            var subs = ConversionSlots(slot);
            if (subs.Count == 0) return false;
            var labels = new List<string>();
            foreach (var s in subs) labels.Add(s.GetTitle());
            WrathAccess.Screens.ChoiceSubmenuScreen.Open(slot.GetTitle(), labels, -1, i => PickConversion(subs[i]),
                i => OpenSlotTooltip(subs[i]));
            return true;
        }

        /// <summary>The slot's flyout entries (variants, spontaneous conversions, toggle sets, ...) as
        /// mechanic slots — the game's own list, in its order; empty when the slot converts to nothing.</summary>
        internal static List<MechanicActionBarSlot> ConversionSlots(MechanicActionBarSlot slot)
        {
            var subs = new List<MechanicActionBarSlot>();
            var conv = slot?.GetConvertedAbilityData();
            if (conv != null && conv.Count > 0) subs.AddRange(conv.GetMechanicSlots(slot.Unit));
            return subs;
        }

        /// <summary>The flyout entry's game tooltip (each entry is a full slot with the same hover
        /// tooltip as a bar slot) in the drill-in reader.</summary>
        internal static void OpenSlotTooltip(MechanicActionBarSlot sub)
        {
            var tpl = sub?.GetTooltipTemplate();
            if (tpl != null) WrathAccess.Screens.TooltipScreen.Open(tpl);
        }

        /// <summary>Use one flyout entry: aim/cast that variant (self-cast straight away), or for an
        /// activatable variant its own click (the toggle).</summary>
        internal static void PickConversion(MechanicActionBarSlot sub)
        {
            var subAbility = AbilityOf(sub);
            if (subAbility == null)
            {
                // The flyout's own slot kind (MechanicActionBarSlotSpontaneusConvertedSpell — not a
                // spell/ability slot) and activatable variants: the slot's own click. A self-cast
                // fires right here (queued while paused), an aim enters the game's targeting; say
                // which, since neither path speaks on its own.
                if (!sub.IsPossibleActive()) { Tts.Speak(Loc.T("action.cant_use"), interrupt: true); return; }
                var spell = ConvertedSpell(sub);
                sub.OnClick();
                if (spell != null && spell.TargetAnchor != AbilityTargetAnchor.Owner)
                    Tts.Speak(Loc.T("target.begin", new { name = sub.GetTitle() }), interrupt: true);
                else
                    Tts.Speak(Loc.T("actionbar.using", new { name = sub.GetTitle() }), interrupt: true);
                return;
            }
            if (!sub.IsPossibleActive()) { Tts.Speak(Loc.T("action.cant_use"), interrupt: true); return; }
            if (subAbility.TargetAnchor == AbilityTargetAnchor.Owner)
            {
                CastOnSelf(subAbility);
                Tts.Speak(Loc.T("actionbar.using", new { name = sub.GetTitle() }), interrupt: true);
                return;
            }
            Begin(subAbility, sub.GetTitle());
        }

        // The flyout entry's ability: MechanicActionBarSlotSpontaneusConvertedSpell keeps it in a
        // public FIELD named Spell (the class isn't a spell slot subtype).
        private static readonly System.Reflection.FieldInfo ConvertedSpellField =
            HarmonyLib.AccessTools.Field(typeof(MechanicActionBarSlotSpontaneusConvertedSpell), "Spell");
        private static AbilityData ConvertedSpell(MechanicActionBarSlot sub)
        {
            if (!(sub is MechanicActionBarSlotSpontaneusConvertedSpell) || ConvertedSpellField == null) return null;
            try { return ConvertedSpellField.GetValue(sub) as AbilityData; } catch { return null; }
        }

        private static void Begin(AbilityData ability, string announceName)
        {
            Handler?.SetAbility(ability);
            if (announceName != null) Tts.Speak(Loc.T("target.begin", new { name = announceName }), interrupt: true);
        }

        private static void CastOnSelf(AbilityData ability)
        {
            var caster = ability?.Caster?.Unit;
            if (caster == null) return;
            caster.Commands.Run(UnitUseAbility.CreateCastCommand(ability, caster)); // game's factory (matches OnClick)
        }

        public void CommitAt(UnitEntityData unit, Vector3 point)
        {
            var ability = Handler != null ? Handler.SelectedAbility : null;
            if (ability == null) return;
            var go = unit != null && unit.View != null ? unit.View.gameObject : null;

            // Turn-based cast on an out-of-reach target - ANY ability, not just touch. Vanilla
            // issues the command regardless: touch spells silently cast onto a held charge (see
            // TouchApproachPatch), and ranged/point casts walk the move action toward the target,
            // force-finish out of range, and BURN THE TURN with nothing cast (Create Pit repro -
            // both actions consumed). Sighted players are warned off by the red path preview; we
            // gate the order up front instead: approach-then-cast when the MOVE action's range
            // covers the walk (the standard action must survive for the cast itself), and REFUSE
            // ALOUD with the exact reason when it can't.
            bool wantApproach = false;
            var caster = ability.Caster != null ? ability.Caster.Unit : null;
            if (CombatMode.InTurnBased && caster != null && (unit == null || unit != caster)
                && caster == CombatMode.CurrentUnit && caster.IsDirectlyControllable
                && ability.TargetAnchor != AbilityTargetAnchor.Owner)
            {
                var targetPos = unit != null ? unit.Position : point;
                float reach = ability.GetApproachDistance(unit);
                // The command system's own "am I in range" test (same statics UnitCommand.Start uses),
                // including its LOS rule (UnitUseAbility: LOS unless the ability opts out) so the
                // populated path ends somewhere the cast can actually happen.
                bool los = ability.Blueprint
                    .GetComponent<Kingmaker.UnitLogic.Abilities.Components.TargetCheckers.ILineOfSightIgnore>() == null;
                bool inReach = UnitCommand.IsUnitCloseEnough(targetPos, caster.Position,
                    caster.EyePosition, reach, needLOS: los, ignoreBlockerRadius: 0f);
                if (!inReach)
                {
                    // A full-round cast can never share the turn with movement.
                    if (ability.RequireFullRoundAction)
                    {
                        Tts.Speak(Loc.T("combat.full_round_too_far"), interrupt: true);
                        return;
                    }
                    // No time for both the walk and the cast (surprise round, staggered, standard
                    // spent): refuse with the action-economy reason, not "too far".
                    if (CombatMode.MoveThenActBlocked(caster))
                    {
                        Tts.Speak(Loc.T("combat.cant_move_and_act"), interrupt: true);
                        return; // no path computed, nothing to cancel
                    }
                    // TryApproach also POPULATES the path, so the issued command has a route to walk.
                    if (CombatMode.TryApproach(targetPos, reach, out float walk, out float moveRange, needLOS: los)
                        && walk <= moveRange)
                        wantApproach = true;
                    else
                    {
                        CombatMode.CancelPathReservation(); // no command follows the computed path
                        Tts.Speak(Loc.T("combat.too_far_to_cast"), interrupt: true);
                        return;
                    }
                }
            }

            // In-reach cast: no path was computed, so drop any stale reservations before issuing.
            if (CombatMode.InTurnBased && !wantApproach) CombatMode.CancelPathReservation();

            // Let the game validate + cast (OnClick: GetTarget, restrictions incl. mount delegation, the cast
            // command, pointer-mode clear). On refusal it raises IWarningNotificationUIHandler with the exact
            // reason, which WarningReader speaks — so we don't second-guess it. OnClick returns true only if
            // it actually issued the cast.
            if (Handler.OnClick(go, point, 0))
            {
                // Sticky-touch only: the held-charge patch turns vanilla's cast-in-place into the
                // approach-then-cast we verified above. Ranged/point casts approach natively.
                if (wantApproach && ability.Blueprint.StickyTouch != null)
                {
                    var cmd = caster.Commands.GetCommand<UnitUseAbility>();
                    if (cmd != null && cmd.Ability != null && cmd.Ability.Blueprint == ability.Blueprint)
                        WrathAccess.Patches.TouchApproachPatch.Enable(cmd);
                }
                CombatMode.NoteIssuedCommand(caster);
                Tts.Speak(unit != null ? Loc.T("target.cast_on", new { name = unit.CharacterName }) : Loc.T("target.cast"), interrupt: true);
            }
        }

        public void Cancel()
        {
            Game.Instance?.ClickEventsController?.ClearPointerMode(); // → DropAbility()
            Tts.Speak(Loc.T("target.cancelled"), interrupt: true);
        }

        public void Tick() { } // abilities need no per-frame upkeep
    }
}
