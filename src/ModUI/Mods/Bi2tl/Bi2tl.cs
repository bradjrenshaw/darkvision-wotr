using System;
using System.Collections;
using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Localization;
using Owlcat.Runtime.UI.Controls.Button;
using UnityEngine;

namespace WrathAccess.ModUI.Mods.Bi2tl
{
    /// <summary>
    /// Buff It 2 The Limit (Unity Mod Manager id <c>BuffIt2TheLimit</c>; the continuation of Bubble
    /// Buffs), reached entirely by reflection — see <see cref="Reflect"/>. The mod draws its own
    /// window inside the spellbook screen with ordinary Unity UI, which our IMGUI reader cannot see,
    /// so <see cref="Screens.Bi2tlScreen"/> mirrors that window from the mod's DATA: this class is the
    /// one place that knows the mod's member names.
    ///
    /// Reading comes from the model (<c>BufferState</c> / <c>BubbleBuff</c> / <c>BuffProvider</c>).
    /// Acting uses the mod's own controls where it keeps them in fields (the target portraits, "add
    /// to all"), so its click handlers run unchanged; where a control is only a local in the mod's
    /// window-building code, the handler's few lines are repeated here against the model, followed by
    /// the same Recalculate / Save the handler calls.
    ///
    /// Objects go stale: the mod rebuilds every buff and provider whenever the party or a spellbook
    /// changes. Nothing here is held across frames — callers keep a key (<see cref="KeyId"/>) and
    /// re-resolve.
    /// </summary>
    internal static class Bi2tl
    {
        public const string AssemblyName = "BuffIt2TheLimit";
        private const string Ns = "BuffIt2TheLimit.";

        private static System.Reflection.Assembly _asm;
        private static int _lookedFrame = -1000;

        private static System.Reflection.Assembly Asm
        {
            get
            {
                // Mods load at start-up; looking again now and then costs nothing and covers a late load.
                if (_asm == null && Time.frameCount - _lookedFrame > 120)
                {
                    _lookedFrame = Time.frameCount;
                    _asm = Reflect.Assembly(AssemblyName);
                }
                return _asm;
            }
        }

        public static void Reset()
        {
            _asm = null;
            _lookedFrame = -1000;
        }

        private static Type T(string name) => Asm?.GetType(Ns + name, false);

        /// <summary>Is the mod loaded at all?</summary>
        public static bool Present => Asm != null;

        private static object Global => Reflect.Get(T("GlobalBubbleBuffer"), "Instance");

        /// <summary>The mod's controller on the spellbook screen; null until an area has loaded.</summary>
        public static object Controller
        {
            get
            {
                var c = Reflect.Get(Global, "SpellbookController");
                return c as UnityEngine.Object != null ? c : null; // a destroyed component is only "null" to Unity
            }
        }

        public static object State => Reflect.Get(Controller, "state");
        public static object View => Reflect.Get(Controller, "view");
        private static object Saved => Reflect.Get(State, "SavedState");

        /// <summary>Is the mod's own window showing? (Its own flag only means "the party bar is hidden".)</summary>
        public static bool WindowOpen
        {
            get
            {
                var root = Reflect.Get(Controller, "Root") as GameObject;
                return root != null && root.activeInHierarchy;
            }
        }

        /// <summary>The mod's own text for one of its keys, in the game's language.</summary>
        public static string L(string key)
        {
            var s = Reflect.Call(T("Config.Language"), "Get", key, LocalizationManager.CurrentLocale) as string;
            return string.IsNullOrEmpty(s) ? key : s;
        }

        // ---- window ----

        /// <summary>The spellbook's "Buff Setup" / "Exit" button.</summary>
        public static void Toggle() => Reflect.Call(Controller, "ToggleBuffMode");

        /// <summary>The HUD's "Open Buff Menu" button: opens the spellbook, then the window.</summary>
        public static void OpenMenu() => Reflect.Call(Global, "OpenBuffMenu");

        /// <summary>Cast a buff group ("Long" = the one shown as Normal, "Quick", "Important").</summary>
        public static void Execute(string group)
            => Reflect.Call(T("GlobalBubbleBuffer"), "Execute", Reflect.Enum(T("BuffGroup"), group));

        /// <summary>Would a cast do nothing right now? (The mod returns silently in combat unless allowed.)</summary>
        public static bool BlockedByCombat
            => Kingmaker.Game.Instance?.Player?.IsInCombat == true && !Reflect.Bool(State, "AllowInCombat");

        // ---- the calls the mod's own handlers end with ----

        /// <summary>Re-plan every buff, refresh the mod's window and save. Only call while the mod's
        /// window exists (it does whenever our screen is up): before that, the UI refresh would
        /// swallow the "list changed" flag and leave the sighted list empty.</summary>
        public static void Recalculate() => Reflect.Call(State, "Recalculate", true);

        public static void Save() => Reflect.Call(State, "Save");
        public static void SaveShallow() => Reflect.Call(State, "Save", true);
        public static void RefreshFiltering() => Reflect.Call(Controller, "RefreshFiltering");

        /// <summary>Re-sync the mod's own detail panel (its check boxes) with the model.</summary>
        public static void RefreshDetails()
        {
            try { (Reflect.Get(Controller, "UpdateDetailsView") as Action)?.Invoke(); }
            catch (Exception e) { Main.Log?.Error("[bi2tl] detail refresh: " + e.Message); }
        }

        // ---- buffs ----

        /// <summary>A buff's identity across the mod's rebuilds (spell guid + metamagic + archmage).</summary>
        public static string KeyId(object buff)
        {
            var key = Reflect.Get(buff, "Key");
            if (key == null) return null;
            return Reflect.Get(key, "Guid") + ":" + Convert.ToInt32(Reflect.Get(key, "MetamagicMask")) + ":" + Reflect.Bool(key, "Archmage");
        }

        private static readonly Dictionary<object, object> _byKey = new Dictionary<object, object>();

        /// <summary>The buffs the mod's list is showing, in its order: its own sort and its own
        /// filters, read off the row widgets it shows or hides.</summary>
        public static void VisibleBuffs(List<object> into)
        {
            var list = Reflect.Get(State, "BuffList") as IEnumerable;
            if (list == null) return;
            var view = View;
            var widgets = Reflect.Get(view, "buffWidgets") as IDictionary;
            var order = Reflect.Get(view, "DisplayOrder") as IList;
            if (widgets == null || order == null)
            {
                foreach (var b in list) into.Add(b);
                return;
            }
            _byKey.Clear();
            foreach (var b in list)
            {
                var key = Reflect.Get(b, "Key");
                if (key != null) _byKey[key] = b;
            }
            for (int i = 0; i < order.Count; i++)
            {
                var key = Reflect.Get(order[i], "Item1");
                if (key == null || !widgets.Contains(key)) continue;
                var widget = widgets[key] as GameObject;
                object buff;
                if (widget != null && widget.activeSelf && _byKey.TryGetValue(key, out buff)) into.Add(buff);
            }
            _byKey.Clear();
        }

        public static IEnumerable AllBuffs => Reflect.Get(State, "BuffList") as IEnumerable;

        /// <summary>The buff selected in the mod's window (what its detail panel shows).</summary>
        public static object Selected
        {
            get => Reflect.Get(Reflect.Get(View, "currentSelectedSpell"), "Value");
            set => Reflect.Set(Reflect.Get(View, "currentSelectedSpell"), "Value", value);
        }

        // ---- characters ----

        private static Type Bubble => T("Bubble");

        /// <summary>Everyone the window shows as a target: the party and pets, then (when asked for) the reserve.</summary>
        public static IList ConfigGroup => Reflect.Get(Bubble, "ConfigGroup") as IList;

        /// <summary>The active party and pets only.</summary>
        public static IList Group => Reflect.Get(Bubble, "Group") as IList;

        public static bool ShowReserve => Reflect.Bool(Bubble, "ShowReserve");

        /// <summary>The "Show Reserve" button's handler: the mod rebuilds its window for the new
        /// character count, so the selection is put back by key afterwards.</summary>
        public static void ToggleReserve()
        {
            string key = KeyId(Selected);
            Reflect.Set(Bubble, "ShowReserve", !ShowReserve);
            Selected = null;
            Reflect.Call(Controller, "ShowBuffWindow");
            if (key == null) return;
            var all = AllBuffs;
            if (all == null) return;
            foreach (var b in all)
                if (KeyId(b) == key) { Selected = b; break; }
        }

        public static bool Wants(object buff, UnitEntityData unit) => Reflect.Call(buff, "UnitWants", unit) as bool? ?? false;
        public static bool Given(object buff, UnitEntityData unit) => Reflect.Call(buff, "UnitGiven", unit) as bool? ?? false;
        public static bool CanTarget(object buff, UnitEntityData unit) => Reflect.Call(buff, "CanTarget", unit) as bool? ?? false;

        /// <summary>Click the mod's own portrait for the character at this position in
        /// <see cref="ConfigGroup"/> — its handler toggles "wanted", evicts clashing toggles and
        /// re-plans. False when the portrait isn't there (then nothing happened).</summary>
        public static bool ClickTarget(int index)
        {
            var targets = Reflect.Get(View, "targets") as Array;
            if (targets == null || index < 0 || index >= targets.Length) return false;
            var button = Reflect.Get(targets.GetValue(index), "Button") as OwlcatButton;
            if (button == null || !button.Interactable) return false;
            button.OnLeftClick.Invoke();
            return true;
        }

        /// <summary>Click the mod's "Add to all" / "Remove from all".</summary>
        public static bool ClickAll(bool add)
        {
            var go = Reflect.Get(View, add ? "addToAll" : "removeFromAll") as GameObject;
            var button = go != null ? go.GetComponentInChildren<OwlcatButton>() : null;
            if (button == null || !button.Interactable) return false;
            button.OnLeftClick.Invoke();
            return true;
        }

        // ---- tooltips (the same ones the mod attaches to its rows and buttons) ----

        /// <summary>A buff's tooltip: the game's own ability tooltip for a spell, its activatable
        /// tooltip for a song or toggle. Built on demand, never cached.</summary>
        public static Owlcat.Runtime.UI.Tooltips.TooltipBaseTemplate BuffTooltip(object buff)
        {
            if (buff == null) return null;
            var activatable = Reflect.Get(buff, "ActivatableSource") as Kingmaker.UnitLogic.ActivatableAbilities.ActivatableAbility;
            if (Reflect.Bool(buff, "IsActivatable") && activatable != null)
                return new Kingmaker.UI.MVVM._VM.Tooltip.Templates.TooltipTemplateActivatableAbility(activatable);
            var spell = Reflect.Get(buff, "Spell") as Kingmaker.UnitLogic.Abilities.AbilityData;
            return spell?.Blueprint != null ? new Kingmaker.UI.MVVM._VM.Tooltip.Templates.TooltipTemplateAbility(spell.Blueprint) : null;
        }

        /// <summary>The mod's "what will this group cast" tooltip (on its totals and its HUD buttons).</summary>
        public static Owlcat.Runtime.UI.Tooltips.TooltipBaseTemplate GroupTooltip(string group)
        {
            var type = T("TooltipTemplateGroupBuffs");
            var value = GroupValue(group);
            if (type == null || value == null) return null;
            try
            {
                return Activator.CreateInstance(type,
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
                    null, new[] { value }, null) as Owlcat.Runtime.UI.Tooltips.TooltipBaseTemplate;
            }
            catch (Exception e)
            {
                Main.Log?.Error("[bi2tl] group tooltip: " + e.Message);
                return null;
            }
        }

        // ---- enums and small model helpers ----

        public static object GroupValue(string name) => Reflect.Enum(T("BuffGroup"), name);
        public static object HideBlacklisted => Reflect.Enum(T("HideReason"), "Blacklisted");
        public static object CategoryValue(string name) => Reflect.Enum(T("Category"), name);

        /// <summary>Is <paramref name="item"/> in this HashSet of the mod's (a buff's groups, its ignore list)?</summary>
        public static bool InSet(object set, object item) => item != null && (Reflect.Call(set, "Contains", item) as bool? ?? false);

        public static void SetMember(object set, object item, bool present)
        {
            if (set == null || item == null) return;
            Reflect.Call(set, present ? "Add" : "Remove", item);
        }

        /// <summary>The per-character global casting rank (only non-zero ranks are stored).</summary>
        public static int GlobalRank(string unitId)
        {
            var ranks = Reflect.Get(Saved, "CasterRanks") as IDictionary;
            return ranks != null && unitId != null && ranks.Contains(unitId) ? (int)ranks[unitId] : 0;
        }

        public static void SetGlobalRank(string unitId, int rank)
        {
            var saved = Saved;
            if (saved == null || unitId == null) return;
            var ranks = Reflect.Get(saved, "CasterRanks") as IDictionary;
            if (ranks == null)
            {
                var type = Reflect.TypeOf(saved, "CasterRanks");
                if (type == null) return;
                ranks = Activator.CreateInstance(type) as IDictionary;
                Reflect.Set(saved, "CasterRanks", ranks);
            }
            if (rank == 0) ranks.Remove(unitId);
            else ranks[unitId] = rank;
        }

        public static object SavedState => Saved;
    }
}
