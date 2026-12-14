using System;
using System.Collections;
using System.Collections.Generic;
using Kingmaker;
using Kingmaker.Blueprints.Classes.Spells;
using Kingmaker.Blueprints.Facts;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UI.MVVM._VM.ServiceWindows;
using Kingmaker.UnitLogic.Abilities;
using UnityEngine;
using WrathAccess.ModUI;
using WrathAccess.ModUI.Mods.Bi2tl;
using WrathAccess.UI;
using WrathAccess.UI.Graph;

namespace WrathAccess.Screens
{
    /// <summary>
    /// Buff It 2 The Limit's buff-setup window, which the mod opens inside the spellbook screen
    /// ("Buff Setup" there, or "Open Buff Menu" on the HUD). Active exactly while that window shows,
    /// one layer above <see cref="SpellbookScreen"/>, and laid out as the window is, in its order:
    ///
    /// <code>
    ///   group totals | category tabs | buff list (search box on top) | filters
    ///   selected buff:  options | casters | targets | groups
    ///   settings (the gear) | exit
    /// </code>
    ///
    /// How the mod works, for whoever maintains this: per buff the player marks WHO SHOULD HAVE IT
    /// (targets) and which group(s) it is cast with; the mod picks the caster for each target itself,
    /// walking that buff's caster queue in priority order. The caster controls only steer that pick.
    ///
    /// The buff list is a list of radio buttons: Enter selects a buff (the mod selects on click),
    /// and the detail stops describe the selected one. Escape from the details returns to the list;
    /// Escape from the list leaves buff setup for the spellbook.
    ///
    /// All of the mod's member names live in <see cref="Bi2tl"/>; this file is layout.
    /// </summary>
    public sealed class Bi2tlScreen : Screen
    {
        private const string StopSummary = "bi2tl:summary";
        private const string StopBuffs = "bi2tl:buffs";
        private const string StopFilters = "bi2tl:filters";
        private const string StopCategories = "bi2tl:categories";
        private const string StopOptions = "bi2tl:options";
        private const string StopCasters = "bi2tl:casters";
        private const string StopTargets = "bi2tl:targets";
        private const string StopGroups = "bi2tl:groups";
        private const string StopSettings = "bi2tl:settings";
        private const string StopExit = "bi2tl:exit";

        public Bi2tlScreen() { Wrap = true; }

        public override string Key => "service.Spellbook.buffs";
        public override string ScreenName => Bi2tl.L("buffsetup");
        public override int Layer => 11; // over the spellbook it sits in
        public override object InitialFocusStop => StopBuffs;
        public override IReadOnlyList<WrathAccess.Input.InputCategory> InputCategories => UiAndWindows;

        public override bool IsActive()
            => Bi2tl.Present
               && Game.Instance?.RootUiContext?.CurrentServiceWindow == ServiceWindowsType.Spellbook
               && Bi2tl.WindowOpen;

        public override IEnumerable<ElementAction> GetActions()
        {
            yield return new ElementAction(ActionIds.Back, Message.Localized("ui", "action.close"), _ =>
            {
                var stop = Navigation.FocusedStopKey as string;
                if (stop == StopOptions || stop == StopCasters || stop == StopTargets || stop == StopGroups)
                    Navigation.FocusStop(StopBuffs);
                else Bi2tl.Toggle();
            });
        }

        // The buffs of the build in progress, by key: closures re-resolve through this, because the
        // mod replaces every buff object whenever the party or a spellbook changes.
        private readonly Dictionary<string, object> _buffs = new Dictionary<string, object>();
        private readonly List<object> _visible = new List<object>();
        private float _clearArmedUntil;

        private object Buff(string key)
        {
            object b;
            return key != null && _buffs.TryGetValue(key, out b) ? b : null;
        }

        public override void Build(GraphBuilder b)
        {
            if (Bi2tl.State == null) return;
            try { BuildWindow(b); }
            catch (Exception e)
            {
                // Someone else's model, read by name: a surprise costs one render, not the screen.
                Main.Log?.Error("[bi2tl] build: " + e);
            }
        }

        private void BuildWindow(GraphBuilder b)
        {
            _buffs.Clear();
            var all = Bi2tl.AllBuffs;
            if (all != null)
                foreach (var buff in all)
                {
                    string key = Bi2tl.KeyId(buff);
                    if (key != null) _buffs[key] = buff;
                }

            // Categories come before the list they filter, and the search box heads the list (Up
            // from the first buff reaches it), as in our other screens; the mod draws both under it.
            BuildSummary(b);
            BuildCategories(b);
            BuildBuffs(b);
            BuildFilters(b);

            string selected = Bi2tl.KeyId(Bi2tl.Selected);
            if (Buff(selected) != null)
            {
                string name = Reflect.Str(Buff(selected), "Name") ?? "";
                BuildOptions(b, selected, name);
                BuildCasters(b, selected, name);
                BuildTargets(b, selected, name);
                BuildGroups(b, selected, name);
            }

            BuildSettings(b);
            b.BeginStop(StopExit);
            b.AddItem(ControlId.Structural("bi2tl:exit"), GraphNodes.Button(() => Bi2tl.L("buffexit"), Bi2tl.Toggle));
        }

        // =====================================================================================
        // Group totals (the strip across the top)
        // =====================================================================================

        private static readonly string[] Groups = { "Long", "Quick", "Important" };          // the mod's enum order
        private static readonly string[] GroupLabels = { "group.normal.btn", "group.short.btn", "group.important.btn" };

        private void BuildSummary(GraphBuilder b)
        {
            b.BeginStop(StopSummary).PushContext(Loc.T("bi2tl.totals"), positions: false);
            for (int g = 0; g < Groups.Length; g++)
            {
                int gi = g;
                b.AddItem(ControlId.Structural("bi2tl:total:" + Groups[g]), GraphNodes.Text(tooltip: () => Bi2tl.GroupTooltip(Groups[gi]), text: () =>
                {
                    var group = Bi2tl.GroupValue(Groups[gi]);
                    int wanted = 0, done = 0;
                    var buffs = Bi2tl.AllBuffs;
                    if (buffs != null)
                        foreach (var buff in buffs)
                        {
                            if (!Bi2tl.InSet(Reflect.Get(buff, "InGroups"), group)) continue;
                            wanted += Reflect.Int(buff, "Requested");
                            done += Reflect.Int(buff, "Fulfilled");
                        }
                    return Loc.T("bi2tl.total", new { group = Bi2tl.L(GroupLabels[gi]), done, wanted });
                }));
            }
            b.PopContext();
        }

        // =====================================================================================
        // The buff list
        // =====================================================================================

        private void BuildBuffs(GraphBuilder b)
        {
            b.BeginStop(StopBuffs).PushContext(Bi2tl.L("cat.buffs"), Loc.T("role.list"));

            Func<string> search = () => Reflect.Str(Reflect.Get(Bi2tl.Controller, "NameFilter"), "Value") ?? "";
            b.AddItem(ControlId.Structural("bi2tl:search"), new NodeVtable
            {
                Announcements = new List<NodeAnnouncement>
                {
                    GraphNodes.LabelPart(() => Loc.T("modui.search")),
                    new NodeAnnouncement(() => Loc.T("role.edit"), kind: AnnouncementKinds.Role),
                    new NodeAnnouncement(() => search().Length > 0 ? search() : Loc.T("value.blank"), live: true, kind: AnnouncementKinds.Value),
                },
                ExcludeFromSearch = true, // typing letters in the list looks for a buff, not for this box
                OnActivate = () => ModTextEntryScreen.Open(Loc.T("modui.search"), search(), text =>
                {
                    Reflect.Set(Reflect.Get(Bi2tl.Controller, "NameFilter"), "Value", text ?? "");
                    Bi2tl.RefreshFiltering();
                }),
            });

            _visible.Clear();
            Bi2tl.VisibleBuffs(_visible);
            int rows = 0;
            for (int i = 0; i < _visible.Count; i++)
            {
                string key = Bi2tl.KeyId(_visible[i]);
                if (key == null) continue;
                var id = ControlId.Structural("bi2tl:buff:" + key);
                string name = BuffName(_visible[i]);
                Func<string> status = () => Status(Buff(key));
                bool first = rows == 0;
                b.AddItem(id, new NodeVtable
                {
                    // Coming into the list lands on the selected buff, else the first one — not on the search box.
                    LandHere = () =>
                    {
                        string sel = Bi2tl.KeyId(Bi2tl.Selected);
                        return sel == key || (first && Buff(sel) == null);
                    },
                    // A radio button, like every other pick-one list of ours: moving through the list
                    // only reads; Enter selects (the mod selects on click), and the detail stops then
                    // describe that buff.
                    ControlType = ControlTypes.RadioButton,
                    Announcements = new List<NodeAnnouncement>
                    {
                        GraphNodes.LabelPart(() => name),
                        new NodeAnnouncement(status, live: true, kind: AnnouncementKinds.Value),
                        GraphNodes.SelectedPart(() => Bi2tl.KeyId(Bi2tl.Selected) == key),
                    },
                    SearchText = () => name,
                    StateText = () => Bi2tl.KeyId(Bi2tl.Selected) == key ? Loc.T("state.selected") : null,
                    // The spell's (or song's) own game tooltip, as on the mod's row and in the spellbook.
                    OnTooltip = () =>
                    {
                        var template = Bi2tl.BuffTooltip(Buff(key));
                        if (template != null) TooltipScreen.Open(template);
                    },
                    OnActivate = () =>
                    {
                        UiSound.Play(Kingmaker.UI.UISoundType.ButtonClick);
                        Select(key);
                    },
                });
                rows++;
            }
            if (rows == 0)
                b.AddItem(ControlId.Structural("bi2tl:nobuffs"), GraphNodes.Text(() => Loc.T("bi2tl.no_buffs")));
            b.PopContext();
        }

        private void Select(string key)
        {
            var buff = Buff(key);
            if (buff != null && Bi2tl.KeyId(Bi2tl.Selected) != key) Bi2tl.Selected = buff;
        }

        private static string BuffName(object buff)
        {
            string name = Reflect.Str(buff, "Name") ?? "";
            // The mod marks metamagic with icons and its log with initials ("[EX]"); spell the names out.
            var metas = Reflect.Get(buff, "Metamagics") as Array;
            if (metas != null)
                foreach (var m in metas)
                {
                    string text = MetamagicName(m);
                    if (!string.IsNullOrEmpty(text)) name += ", " + text;
                }
            if (Reflect.Bool(buff, "IsMass")) name += ", " + Loc.T("bi2tl.mass");
            return name;
        }

        private static string MetamagicName(object metamagic)
        {
            try
            {
                var names = Kingmaker.Blueprints.Root.LocalizedTexts.Instance.MetamagicNames;
                return names.GetText((Kingmaker.UnitLogic.Abilities.Metamagic)metamagic);
            }
            catch { return metamagic?.ToString(); }
        }

        // "casting 4 of 6, 3 available" — the status line the mod writes under each buff's name.
        private static string Status(object buff)
        {
            if (buff == null) return null;
            int wanted = Reflect.Int(buff, "Requested"), done = Reflect.Int(buff, "Fulfilled");
            string text = wanted > 0 ? Loc.T("bi2tl.casting", new { done, wanted }) : "";
            var avail = Reflect.Get(buff, "AvailableAndSelfOnly");
            int normal = Reflect.Int(avail, "Item1"), self = Reflect.Int(avail, "Item2");
            // The mod prints "normal + clamped": the second number is casts from sources that are used
            // once per run — self-only casters, and every caster of a mass buff (one cast covers all).
            string available = normal + self >= 100 ? Bi2tl.L("available.atwill")
                : Reflect.Bool(buff, "IsMass") ? Loc.T("bi2tl.available", new { count = normal + self })
                : self > 0 ? Loc.T("bi2tl.available_self", new { count = normal, self })
                : Loc.T("bi2tl.available", new { count = normal });
            return text.Length > 0 ? text + ", " + available : available;
        }

        // =====================================================================================
        // Filters and category tabs (under the list)
        // =====================================================================================

        private void BuildFilters(GraphBuilder b)
        {
            b.BeginStop(StopFilters).PushContext(Loc.T("bi2tl.filters"), positions: false);
            FilterToggle(b, "ShowHidden", "showhidden");
            FilterToggle(b, "ShowShort", "showshort");
            FilterToggle(b, "ShowRequested", "showreq");
            FilterToggle(b, "ShowNotRequested", "showNOTreq");
            FilterToggle(b, "SortByName", "sort.name");
            b.PopContext();
        }

        // The filter check boxes are bound to public reactive flags on the mod's controller; setting
        // the flag is what its own check box does.
        private static void FilterToggle(GraphBuilder b, string field, string label)
        {
            Func<bool> on = () => Reflect.Bool(Reflect.Get(Bi2tl.Controller, field), "Value");
            b.AddItem(ControlId.Structural("bi2tl:filter:" + field), GraphNodes.Toggle(
                () => Bi2tl.L(label), on, () =>
                {
                    Reflect.Set(Reflect.Get(Bi2tl.Controller, field), "Value", !on());
                    Bi2tl.RefreshFiltering();
                }));
        }

        private static readonly string[] Categories = { "Buff", "Ability", "Equipment", "Song", "Toggle" };
        private static readonly string[] CategoryLabels = { "cat.buffs", "cat.Abilities", "cat.Equipment", "cat.Songs", "cat.Toggles" };

        private void BuildCategories(GraphBuilder b)
        {
            b.BeginStop(StopCategories).PushContext(Loc.T("bi2tl.categories"), Loc.T("role.list"));
            for (int i = 0; i < Categories.Length; i++)
            {
                int ci = i;
                b.AddItem(ControlId.Structural("bi2tl:cat:" + Categories[i]), GraphNodes.Tab(
                    () => Bi2tl.L(CategoryLabels[ci]),
                    () => Equals(Reflect.Get(Reflect.Get(Bi2tl.Controller, "CurrentCategory"), "Value"), Bi2tl.CategoryValue(Categories[ci])),
                    () => Reflect.Set(Reflect.Get(Bi2tl.Controller, "CurrentCategory"), "Value", Bi2tl.CategoryValue(Categories[ci]))));
            }
            b.PopContext();
        }

        // =====================================================================================
        // The selected buff: options
        // =====================================================================================

        private static readonly string[] PriorityKeys =
        {
            "priority.spells-scrolls-potions", "priority.spells-potions-scrolls", "priority.scrolls-spells-potions",
            "priority.scrolls-potions-spells", "priority.potions-spells-scrolls", "priority.potions-scrolls-spells",
        };

        private static string PriorityText(int value)
            => value < 0 || value >= PriorityKeys.Length ? Bi2tl.L("priority.useglobal") : Bi2tl.L(PriorityKeys[value]);

        private static bool HasProvider(object buff, string sourceType)
        {
            var queue = Reflect.Get(buff, "CasterQueue") as IList;
            if (queue == null) return false;
            for (int i = 0; i < queue.Count; i++)
                if (Reflect.Get(queue[i], "SourceType")?.ToString() == sourceType) return true;
            return false;
        }

        // A check box over one of a buff's public flags. `then` is what the mod's handler does next.
        private void BuffToggle(GraphBuilder b, string key, string field, string label, Action then, string tooltip = null)
        {
            var vt = GraphNodes.Toggle(
                () => Bi2tl.L(label),
                () => Reflect.Bool(Buff(key), field),
                () =>
                {
                    var buff = Buff(key);
                    if (buff == null) return;
                    Reflect.Set(buff, field, !Reflect.Bool(buff, field));
                    then();
                });
            if (tooltip != null) Describe(vt, Bi2tl.L(tooltip));
            b.AddItem(ControlId.Structural("bi2tl:opt:" + key + ":" + field), vt);
        }

        private static void SaveAndRefresh()
        {
            Bi2tl.Save();
            Bi2tl.RefreshDetails();
        }

        private void BuildOptions(GraphBuilder b, string key, string name)
        {
            var buff = Buff(key);
            b.BeginStop(StopOptions).PushContext(Loc.T("bi2tl.options", new { name }), positions: false);

            // "Hide ability"
            b.AddItem(ControlId.Structural("bi2tl:opt:" + key + ":hide"), GraphNodes.Toggle(
                () => Bi2tl.L("hideability"),
                () => Reflect.Call(Buff(key), "HideBecause", Bi2tl.HideBlacklisted) as bool? ?? false,
                () =>
                {
                    var live = Buff(key);
                    if (live == null) return;
                    bool hidden = Reflect.Call(live, "HideBecause", Bi2tl.HideBlacklisted) as bool? ?? false;
                    Reflect.Call(live, "SetHidden", Bi2tl.HideBlacklisted, !hidden);
                    Bi2tl.Save();
                    Bi2tl.RefreshFiltering();
                }));

            // The source controls only apply when there is a choice of source (the mod hides them
            // for songs and for equipment-only buffs).
            bool spells = HasProvider(buff, "Spell"), scrolls = HasProvider(buff, "Scroll"),
                 potions = HasProvider(buff, "Potion"), equipment = HasProvider(buff, "Equipment");
            int sources = (spells ? 1 : 0) + (scrolls ? 1 : 0) + (potions ? 1 : 0) + (equipment ? 1 : 0);
            bool equipmentTab = Equals(Reflect.Get(Reflect.Get(Bi2tl.Controller, "CurrentCategory"), "Value"), Bi2tl.CategoryValue("Equipment"));
            bool sourceControls = !equipmentTab && (sources > 1 || spells);
            bool activatable = Reflect.Bool(buff, "IsActivatable");

            if (sourceControls)
            {
                Func<string> priority = () => PriorityText(Reflect.Int(Buff(key), "SourcePriorityOverride", -1));
                Action<int> cycle = dir =>
                {
                    var live = Buff(key);
                    if (live == null) return;
                    int v = Reflect.Int(live, "SourcePriorityOverride", -1) + dir;
                    if (v > 5) v = -1;
                    if (v < -1) v = 5;
                    Reflect.Set(live, "SourcePriorityOverride", v);
                    Reflect.Call(live, "SortProviders");
                    Bi2tl.Recalculate();
                    Bi2tl.RefreshDetails();
                };
                b.AddItem(ControlId.Structural("bi2tl:opt:" + key + ":priority"),
                    Cycler(() => Bi2tl.L("setting-source-priority"), priority, cycle));
                BuffToggle(b, key, "UseExtendRod", "use.extendrod", SaveAndRefresh);
            }
            BuffToggle(b, key, "CastOnCombatStart", "use.combatstart", SaveAndRefresh, "use.combatstart.tooltip");
            if (activatable)
            {
                b.AddItem(ControlId.Structural("bi2tl:opt:" + key + ":rounds"), Stepper(
                    () => Bi2tl.L("deactivate.after.rounds"),
                    () =>
                    {
                        int n = Reflect.Int(Buff(key), "DeactivateAfterRounds");
                        return n == 0 ? Bi2tl.L("nolimit") : n + " " + Bi2tl.L("deactivate.rounds.suffix");
                    },
                    dir =>
                    {
                        var live = Buff(key);
                        if (live == null) return false;
                        int n = Reflect.Int(live, "DeactivateAfterRounds") + dir;
                        if (n < 0) return false;
                        Reflect.Set(live, "DeactivateAfterRounds", n);
                        SaveAndRefresh();
                        return true;
                    }, Bi2tl.L("deactivate.after.rounds.tooltip")));
                BuffToggle(b, key, "DeactivateAfterCombat", "deactivate.after.combat", SaveAndRefresh);
            }
            if (sourceControls)
            {
                // The mod only saves here; re-planning as well makes the "casting n of m" counts follow at once.
                Action replan = () => { Bi2tl.Recalculate(); Bi2tl.RefreshDetails(); };
                if (spells) BuffToggle(b, key, "UseSpells", "use.spells", replan);
                if (scrolls) BuffToggle(b, key, "UseScrolls", "use.scrolls", replan);
                if (potions) BuffToggle(b, key, "UsePotions", "use.potions", replan);
                if (equipment) BuffToggle(b, key, "UseEquipment", "use.equipment", replan);
            }

            // "Ignore effects when checking overwrite": one check box per effect the buff applies.
            var effects = Reflect.Get(Reflect.Get(buff, "BuffsApplied"), "All") as IEnumerable;
            if (effects != null)
            {
                var gid = ControlId.Structural("bi2tl:opt:" + key + ":ignore");
                b.BeginGroup(gid, GraphNodes.Group(() => Bi2tl.L("popout.ignore-overwrite").TrimEnd(':', ' ')));
                if (b.IsExpanded(gid))
                {
                    int n = 0;
                    foreach (var effect in effects)
                    {
                        string effectName = Reflect.Str(effect, "Item1") ?? "";
                        object guid = Reflect.Get(effect, "Item2");
                        if (guid == null) continue;
                        b.AddItem(ControlId.Structural("bi2tl:opt:" + key + ":ignore:" + n++), GraphNodes.Toggle(
                            () => effectName,
                            () => Bi2tl.InSet(Reflect.Get(Buff(key), "IgnoreForOverwriteCheck"), guid),
                            () =>
                            {
                                var set = Reflect.Get(Buff(key), "IgnoreForOverwriteCheck");
                                Bi2tl.SetMember(set, guid, !Bi2tl.InSet(set, guid));
                                Bi2tl.Save();
                            }));
                    }
                }
                b.EndGroup();
            }
            b.PopContext();
        }

        // =====================================================================================
        // The selected buff: casters
        // =====================================================================================

        private static string ProviderId(object provider)
        {
            var who = Reflect.Get(provider, "who") as UnitEntityData;
            var book = Reflect.Get(provider, "book") as Kingmaker.UnitLogic.Spellbook;
            return (who != null ? who.UniqueId : "?") + ":" + Reflect.Get(provider, "SourceType") + ":"
                   + (book?.Blueprint != null ? book.Blueprint.AssetGuid.ToString() : "");
        }

        private object Provider(string buffKey, string providerId)
        {
            var queue = Reflect.Get(Buff(buffKey), "CasterQueue") as IList;
            if (queue == null) return null;
            for (int i = 0; i < queue.Count; i++)
                if (ProviderId(queue[i]) == providerId) return queue[i];
            return null;
        }

        private static string SourceName(object provider)
            => Loc.T("bi2tl.source." + Reflect.Get(provider, "SourceType"));

        // The plan the mod last worked out for a buff: (target id, caster) pairs.
        private static IList Plan(object buff) => Reflect.Get(buff, "ActualCastQueue") as IList;

        /// <summary>How many casts of this buff the plan gives to one caster-and-source.</summary>
        private static int Planned(object buff, object provider)
        {
            var plan = Plan(buff);
            int n = 0;
            for (int i = 0; plan != null && i < plan.Count; i++)
                if (ReferenceEquals(Reflect.Get(plan[i], "Item2"), provider)) n++;
            return n;
        }

        /// <summary>Who the plan has casting this buff on a character. A mass buff has one cast that
        /// covers everyone who wants it, so its single caster answers for all of them.</summary>
        private static object PlannedCaster(object buff, string unitId)
        {
            var plan = Plan(buff);
            if (plan == null || plan.Count == 0) return null;
            for (int i = 0; i < plan.Count; i++)
                if (Reflect.Str(plan[i], "Item1") == unitId) return Reflect.Get(plan[i], "Item2");
            return Reflect.Bool(buff, "IsMass") ? Reflect.Get(plan[0], "Item2") : null;
        }

        /// <summary>Is this caster's kind of source switched off for the buff ("Use Scrolls" unticked)?</summary>
        private static bool SourceOff(object buff, object provider)
        {
            switch (Reflect.Get(provider, "SourceType")?.ToString())
            {
                case "Spell": return !Reflect.Bool(buff, "UseSpells");
                case "Scroll": return !Reflect.Bool(buff, "UseScrolls");
                case "Potion": return !Reflect.Bool(buff, "UsePotions");
                case "Equipment": return !Reflect.Bool(buff, "UseEquipment");
                default: return false;
            }
        }

        private static bool HasFact(UnitEntityData unit, object blueprint)
        {
            var fact = blueprint as BlueprintFact;
            return unit != null && fact != null && Kingmaker.UnitLogic.UnitHelper.HasFact(unit, fact);
        }

        private void BuildCasters(GraphBuilder b, string key, string name)
        {
            var buff = Buff(key);
            var queue = Reflect.Get(buff, "CasterQueue") as IList;
            b.BeginStop(StopCasters).PushContext(Loc.T("bi2tl.casters", new { name }), positions: false);
            if (queue == null || queue.Count == 0)
            {
                b.AddItem(ControlId.Structural("bi2tl:nocasters:" + key), GraphNodes.Text(() => Loc.T("bi2tl.no_casters")));
                b.PopContext();
                return;
            }
            bool activatable = Reflect.Bool(buff, "IsActivatable");
            var seen = new HashSet<string>();
            for (int i = 0; i < queue.Count; i++)
            {
                string pid = ProviderId(queue[i]);
                if (!seen.Add(pid)) continue;
                var who = Reflect.Get(queue[i], "who") as UnitEntityData;
                string unitName = who != null ? who.CharacterName : "?";
                string source = SourceName(queue[i]);
                string unitId = who != null ? who.UniqueId : null;
                string idBase = "bi2tl:caster:" + key + ":" + pid;

                // One group per caster and source ("Seelah, scroll"). The mod shows one portrait per
                // character and pages between that character's sources inside a pop-out.
                Func<string> credits = () =>
                {
                    var p = Provider(key, pid);
                    if (p == null) return null;
                    if (Reflect.Bool(p, "Banned")) return Loc.T("bi2tl.banned");
                    var live = Buff(key);
                    if (SourceOff(live, p)) return Loc.T("bi2tl.source_off");
                    // The mod's number is what is LEFT after its current plan has taken its casts
                    // (a caster whose every cast is planned shows 0), so say what the plan uses too.
                    int planned = Planned(live, p);
                    int left = Reflect.Int(p, "AvailableCredits");
                    bool mass = Reflect.Bool(live, "IsMass");
                    // And it counts what ONE run can use, not spell slots: a spell that centres on
                    // its caster (Mirror Image, Bless) is cast once per run however many are prepared.
                    if (Reflect.Int(p, "clamp", int.MaxValue) == 1)
                        return planned > 0 ? Loc.T(mass ? "bi2tl.plan_once" : "bi2tl.plan_once_self")
                            : Loc.T(mass ? "bi2tl.once" : "bi2tl.once_self");
                    string remaining = left >= 100 ? Bi2tl.L("available.atwill")
                        : left == 1 ? Loc.T("bi2tl.cast_one") : Loc.T("bi2tl.casts", new { count = left });
                    return planned > 0 ? Loc.T("bi2tl.plan", new { count = planned, left = remaining }) : remaining;
                };
                var gid = ControlId.Structural(idBase);
                b.BeginGroup(gid, new NodeVtable
                {
                    ControlType = ControlTypes.Group,
                    Announcements = new List<NodeAnnouncement>
                    {
                        GraphNodes.LabelPart(() => Loc.T("bi2tl.caster", new { name = unitName, source })),
                        new NodeAnnouncement(credits, live: true, kind: AnnouncementKinds.Value),
                    },
                    SearchText = () => unitName,
                    OnTooltip = () =>
                    {
                        string detail = CasterDetail(Provider(key, pid));
                        if (!string.IsNullOrEmpty(detail)) Tts.Speak(detail);
                    },
                });
                if (b.IsExpanded(gid))
                {
                    // "Limit casts to" (not for at-will sources: the mod greys its arrows there)
                    if (Reflect.Int(queue[i], "AvailableCreditsNoCap") < 100)
                        b.AddItem(ControlId.Structural(idBase + ":cap"), Stepper(
                            () => Bi2tl.L("limitcasts"),
                            () =>
                            {
                                var p = Provider(key, pid);
                                int cap = Reflect.Int(p, "CustomCap", -1);
                                return cap < 0 ? Bi2tl.L("nolimit") : Loc.T("bi2tl.cap", new { cap, max = Reflect.Int(p, "MaxCap") });
                            },
                            dir =>
                            {
                                var live = Buff(key);
                                var p = Provider(key, pid);
                                var q = Reflect.Get(live, "CasterQueue") as IList;
                                if (p == null || q == null) return false;
                                int cap = Reflect.Int(p, "CustomCap", -1);
                                if (cap == -1 && dir > 0) return false; // already unlimited
                                if (cap == 0 && dir < 0) return false;
                                Reflect.Call(live, "AdjustCap", q.IndexOf(p), dir);
                                Bi2tl.Recalculate();
                                return true;
                            }));

                    if (!activatable)
                    {
                        // "Priority (all buffs)": one rank per character, used by every buff.
                        b.AddItem(ControlId.Structural(idBase + ":rank"), Stepper(
                            () => Bi2tl.L("caster.rank.global"),
                            () => Bi2tl.GlobalRank(unitId).ToString(),
                            dir =>
                            {
                                Bi2tl.SetGlobalRank(unitId, Bi2tl.GlobalRank(unitId) + dir);
                                var buffs = Bi2tl.AllBuffs;
                                if (buffs != null)
                                    foreach (var other in buffs) Reflect.Call(other, "SortProviders");
                                Bi2tl.Recalculate();
                                return true;
                            }, Bi2tl.L("caster.rank-tooltip")));

                        // "Priority (this buff)": back on the character's own rank clears the override.
                        b.AddItem(ControlId.Structural(idBase + ":buffrank"), Stepper(
                            () => Bi2tl.L("caster.rank.buff"),
                            () => (Reflect.Get(Provider(key, pid), "PriorityOverride") as int? ?? Bi2tl.GlobalRank(unitId)).ToString(),
                            dir =>
                            {
                                var p = Provider(key, pid);
                                if (p == null) return false;
                                int global = Bi2tl.GlobalRank(unitId);
                                int next = (Reflect.Get(p, "PriorityOverride") as int? ?? global) + dir;
                                Reflect.Set(p, "PriorityOverride", next == global ? null : (object)next);
                                Reflect.Call(Buff(key), "SortProviders");
                                Bi2tl.Recalculate();
                                return true;
                            }, Bi2tl.L("caster.rank-tooltip")));
                    }

                    ProviderToggle(b, key, pid, idBase, "Banned", "bancasts");

                    // The class-specific switches, shown where the mod enables them.
                    var spell = Reflect.Get(queue[i], "spell") as AbilityData;
                    bool transmuter = spell != null && spell.IsArcanistSpell && spell.Blueprint.School == SpellSchool.Transmutation;
                    if (transmuter && HasFact(who, Reflect.Get(Bi2tl.Controller, "PowerfulChangeFeature")))
                        ProviderToggle(b, key, pid, idBase, "PowerfulChange", "use.powerfulchange");
                    if (transmuter && HasFact(who, Reflect.Get(Bi2tl.Controller, "ShareTransmutationFeature")))
                        ProviderToggle(b, key, pid, idBase, "ShareTransmutation", "use.sharetransmutation");
                    if (spell != null && HasFact(who, Reflect.Get(Reflect.Assembly(Bi2tl.AssemblyName)?.GetType("BuffIt2TheLimit.BubbleBlueprints"), "ReservoirBaseAbility")))
                        ProviderToggle(b, key, pid, idBase, "ReservoirCLBuff", "use.reservoirclbuff");
                    if (HasFact(who, Reflect.Get(Bi2tl.Controller, "AzataZippyMagicFeature")) && !Reflect.Bool(buff, "IsMass")
                        && (Reflect.Bool(queue[i], "ShareTransmutation") || !Reflect.Bool(queue[i], "SelfCastOnly")))
                        ProviderToggle(b, key, pid, idBase, "AzataZippyMagic", "use.azatazippymagic");
                }
                b.EndGroup();
            }
            b.PopContext();
        }

        // What the mod's tooltip on a caster portrait says about one source: which spellbook and
        // spell level (or which scroll, potion or item), how many are left, and whether a Use Magic
        // Device check is needed.
        private static string CasterDetail(object provider)
        {
            if (provider == null) return null;
            string type = Reflect.Get(provider, "SourceType")?.ToString();
            var spell = Reflect.Get(provider, "spell") as AbilityData;
            var item = Reflect.Get(provider, "SourceItem") as Kingmaker.Items.ItemEntity;
            var who = Reflect.Get(provider, "who") as UnitEntityData;
            int credits = Reflect.Int(provider, "AvailableCredits");
            string itemName = item?.Blueprint != null ? item.Blueprint.Name : (spell?.Blueprint != null ? spell.Blueprint.Name : "");
            var parts = new List<string>();
            switch (type)
            {
                case "Spell":
                    var book = Reflect.Get(provider, "book") as Kingmaker.UnitLogic.Spellbook;
                    parts.Add(string.Format(Bi2tl.L("tooltip.source.spell"), book?.Blueprint != null ? book.Blueprint.Name : "", spell != null ? spell.SpellLevel : 0));
                    if (credits < 100) parts.Add(string.Format(Bi2tl.L("tooltip.source.stacks"), credits));
                    break;
                case "Scroll":
                    parts.Add(string.Format(Bi2tl.L("tooltip.source.scroll"), itemName));
                    parts.Add(string.Format(Bi2tl.L("tooltip.source.stacks"), credits));
                    break;
                case "Potion":
                    parts.Add(string.Format(Bi2tl.L("tooltip.source.potion"), itemName));
                    parts.Add(string.Format(Bi2tl.L("tooltip.source.stacks"), credits));
                    break;
                case "Equipment":
                    parts.Add(string.Format(Bi2tl.L("tooltip.source.equipment"), itemName));
                    parts.Add(string.Format(Bi2tl.L("tooltip.source.charges"), credits));
                    break;
                default:
                    return null;
            }
            if ((type == "Scroll" || type == "Equipment") && who != null && spell?.Blueprint != null)
            {
                bool onClassList = false;
                foreach (var b in who.Spellbooks)
                {
                    var levels = b.Blueprint.SpellList?.SpellsByLevel;
                    if (levels == null) continue;
                    foreach (var level in levels)
                        if (level.Spells.Contains(spell.Blueprint)) { onClassList = true; break; }
                    if (onClassList) break;
                }
                if (!onClassList) parts.Add(string.Format(Bi2tl.L("tooltip.source.umd"), Reflect.Int(provider, "ScrollDC")));
            }
            if (Reflect.Bool(provider, "SelfCastOnly")) parts.Add(Bi2tl.L("tooltip.source.selfonly"));
            return string.Join(". ", parts);
        }

        private void ProviderToggle(GraphBuilder b, string key, string pid, string idBase, string field, string label)
        {
            b.AddItem(ControlId.Structural(idBase + ":" + field), GraphNodes.Toggle(
                () => Bi2tl.L(label),
                () => Reflect.Bool(Provider(key, pid), field),
                () =>
                {
                    var p = Provider(key, pid);
                    if (p == null) return;
                    Reflect.Set(p, field, !Reflect.Bool(p, field));
                    Bi2tl.Recalculate();
                }));
        }

        // =====================================================================================
        // The selected buff: targets and groups
        // =====================================================================================

        private void BuildTargets(GraphBuilder b, string key, string name)
        {
            b.BeginStop(StopTargets).PushContext(Loc.T("bi2tl.targets", new { name }), Loc.T("role.list"));
            var group = Bi2tl.ConfigGroup;
            int active = Bi2tl.Group != null ? Bi2tl.Group.Count : int.MaxValue;
            for (int i = 0; group != null && i < group.Count; i++)
            {
                var unit = group[i] as UnitEntityData;
                if (unit == null) continue;
                int index = i;
                bool reserve = i >= active;
                string unitName = unit.CharacterName;
                Func<string> state = () =>
                {
                    var buff = Buff(key);
                    if (buff == null) return null;
                    string s = !Bi2tl.CanTarget(buff, unit) ? Loc.T("bi2tl.target.cannot")
                        : !Bi2tl.Wants(buff, unit) ? Loc.T("bi2tl.target.not_wanted")
                        : Bi2tl.Given(buff, unit) ? Covered(buff, unit)
                        : Loc.T("bi2tl.target.uncovered");
                    return reserve ? s + ", " + Loc.T("bi2tl.reserve") : s;
                };
                b.AddItem(ControlId.Structural("bi2tl:target:" + key + ":" + unit.UniqueId), new NodeVtable
                {
                    ControlType = ControlTypes.Toggle,
                    Announcements = new List<NodeAnnouncement>
                    {
                        GraphNodes.LabelPart(() => unitName),
                        new NodeAnnouncement(state, live: true, kind: AnnouncementKinds.Value),
                    },
                    SearchText = () => unitName,
                    StateText = state,
                    OnActivate = () =>
                    {
                        var buff = Buff(key);
                        if (buff == null || !Bi2tl.CanTarget(buff, unit)) return;
                        Select(key); // the mod's portrait acts on ITS selection
                        UiSound.Play(Kingmaker.UI.UISoundType.SettingsSwitchToggle);
                        Bi2tl.ClickTarget(index);
                    },
                });
            }
            b.AddItem(ControlId.Structural("bi2tl:target:" + key + ":all"), GraphNodes.Button(
                () => Bi2tl.L("add-all"), () => { Select(key); Bi2tl.ClickAll(true); }));
            b.AddItem(ControlId.Structural("bi2tl:target:" + key + ":none"), GraphNodes.Button(
                () => Bi2tl.L("remove-all"), () => { Select(key); Bi2tl.ClickAll(false); }));
            var reserveButton = GraphNodes.Button(
                () => Bi2tl.L(Bi2tl.ShowReserve ? "reserve.toggle.hide" : "reserve.toggle"), Bi2tl.ToggleReserve);
            Describe(reserveButton, Bi2tl.L("reserve.toggle.tooltip"));
            b.AddItem(ControlId.Structural("bi2tl:target:reserve"), reserveButton);
            b.PopContext();
        }

        // "wanted, Nenio casts it" — the mod only colours the portrait green, but which caster its
        // plan picked is the thing a player checks the casters for.
        private static string Covered(object buff, UnitEntityData unit)
        {
            var caster = PlannedCaster(buff, unit.UniqueId);
            var who = Reflect.Get(caster, "who") as UnitEntityData;
            if (who == null) return Loc.T("bi2tl.target.covered");
            string type = Reflect.Get(caster, "SourceType")?.ToString();
            return type == "Spell" || type == "Song" || type == "Activatable"
                ? Loc.T("bi2tl.target.covered_by", new { caster = who.CharacterName })
                : Loc.T("bi2tl.target.covered_from", new { caster = who.CharacterName, source = SourceName(caster) });
        }

        private void BuildGroups(GraphBuilder b, string key, string name)
        {
            b.BeginStop(StopGroups).PushContext(Loc.T("bi2tl.groups", new { name }), positions: false);
            // The window's order: Normal, Important, Quick.
            GroupToggle(b, key, "Long", "group.normal.btn");
            GroupToggle(b, key, "Important", "group.important.btn");
            GroupToggle(b, key, "Quick", "group.short.btn");
            b.PopContext();
        }

        private void GroupToggle(GraphBuilder b, string key, string group, string label)
        {
            b.AddItem(ControlId.Structural("bi2tl:group:" + key + ":" + group), GraphNodes.Toggle(
                () => Bi2tl.L(label),
                () => Bi2tl.InSet(Reflect.Get(Buff(key), "InGroups"), Bi2tl.GroupValue(group)),
                () =>
                {
                    var set = Reflect.Get(Buff(key), "InGroups");
                    var value = Bi2tl.GroupValue(group);
                    Bi2tl.SetMember(set, value, !Bi2tl.InSet(set, value));
                    SaveAndRefresh();
                }));
        }

        // =====================================================================================
        // Settings (behind the gear)
        // =====================================================================================

        private void BuildSettings(GraphBuilder b)
        {
            b.BeginStop(StopSettings);
            var gid = ControlId.Structural("bi2tl:settings");
            b.BeginGroup(gid, GraphNodes.Group(() => Bi2tl.L("settings")));
            if (b.IsExpanded(gid))
            {
                // Flags with setters on the mod's state: the setter saves.
                StateToggle(b, "AllowInCombat", "setting-in-combat", null);
                StateToggle(b, "BypassArcaneSpellFailure", "setting-bypass-asf", "setting-bypass-asf-tooltip");
                StateToggle(b, "OverwriteBuff", "setting-overwritebuff", "setting-overwritebuff-tooltip");
                StateToggle(b, "VerboseCasting", "setting-verbose", "setting-verbose-tooltip");
                StateToggle(b, "SkipAnimationsOnCombatStart", "setting-skip-combat-anim", null);
                StateToggle(b, "CastAllOnCombatStart", "setting-cast-all-combat-start", "setting-cast-all-combat-start-tooltip");

                // Which sources are scanned at all: stored flags, applied at the next rescan.
                SavedToggle(b, "ScrollsEnabled", "setting-scrolls-enabled");
                SavedToggle(b, "PotionsEnabled", "setting-potions-enabled");
                SavedToggle(b, "EquipmentEnabled", "setting-equipment-enabled");
                SavedToggle(b, "SongsEnabled", "setting-songs-enabled");
                SavedToggle(b, "ActivatablesEnabled", "setting-activatables-enabled");

                b.AddItem(ControlId.Structural("bi2tl:set:umdretries"), Stepper(
                    () => Bi2tl.L("setting-umd-retries"),
                    () => Reflect.Int(Bi2tl.SavedState, "UmdRetries").ToString(),
                    dir =>
                    {
                        int n = Reflect.Int(Bi2tl.SavedState, "UmdRetries") + dir;
                        if (n < 1 || n > 20) return false;
                        Reflect.Set(Bi2tl.SavedState, "UmdRetries", n);
                        Bi2tl.SaveShallow();
                        return true;
                    }, Bi2tl.L("setting-umd-retries-tooltip")));

                string[] umd = { "umd.safeonly", "umd.allowifpossible", "umd.alwaystry" };
                b.AddItem(ControlId.Structural("bi2tl:set:umdmode"), Cycler(
                    () => Bi2tl.L("setting-umd-mode"),
                    () => Bi2tl.L(umd[Mathf.Clamp(SavedInt("UmdMode"), 0, umd.Length - 1)]),
                    dir => SetSavedCycle("UmdMode", dir, umd.Length), Bi2tl.L("setting-umd-mode-tooltip")));
                b.AddItem(ControlId.Structural("bi2tl:set:priority"), Cycler(
                    () => Bi2tl.L("setting-source-priority"),
                    () => PriorityText(Mathf.Clamp(SavedInt("GlobalSourcePriority"), 0, PriorityKeys.Length - 1)),
                    dir => SetSavedCycle("GlobalSourcePriority", dir, PriorityKeys.Length), Bi2tl.L("setting-source-priority-tooltip")));

                Shortcut(b, "shortcut.long", "Long");
                Shortcut(b, "shortcut.quick", "Quick");
                Shortcut(b, "shortcut.important", "Important");
                Shortcut(b, "shortcut.openbuffmenu", null);

                // "Clear all assignments": the mod asks for a second click within three seconds.
                var clear = GraphNodes.Button(() => Bi2tl.L("settings-clear-all"), () =>
                {
                    if (Time.unscaledTime > _clearArmedUntil)
                    {
                        _clearArmedUntil = Time.unscaledTime + 3f;
                        Tts.Speak(Bi2tl.L("settings-clear-all-confirm"));
                        return;
                    }
                    _clearArmedUntil = 0f;
                    int count = Reflect.Call(Bi2tl.State, "ClearAllAssignments") as int? ?? 0;
                    Tts.Speak(string.Format(Bi2tl.L("settings-clear-all-done"), count));
                });
                Describe(clear, Bi2tl.L("settings-clear-all-tooltip"));
                b.AddItem(ControlId.Structural("bi2tl:set:clear"), clear);
            }
            b.EndGroup();
        }

        private static void StateToggle(GraphBuilder b, string property, string label, string tooltip)
        {
            var vt = GraphNodes.Toggle(
                () => Bi2tl.L(label),
                () => Reflect.Bool(Bi2tl.State, property),
                () => Reflect.Set(Bi2tl.State, property, !Reflect.Bool(Bi2tl.State, property)));
            if (tooltip != null) Describe(vt, Bi2tl.L(tooltip));
            b.AddItem(ControlId.Structural("bi2tl:set:" + property), vt);
        }

        private static void SavedToggle(GraphBuilder b, string field, string label)
        {
            b.AddItem(ControlId.Structural("bi2tl:set:" + field), GraphNodes.Toggle(
                () => Bi2tl.L(label),
                () => Reflect.Bool(Bi2tl.SavedState, field),
                () =>
                {
                    Reflect.Set(Bi2tl.SavedState, field, !Reflect.Bool(Bi2tl.SavedState, field));
                    Reflect.Set(Bi2tl.State, "InputDirty", true);
                    Bi2tl.SaveShallow();
                }));
        }

        // The mod stores these two as an enum in one release and an int in another; read either.
        private static int SavedInt(string field)
        {
            var v = Reflect.Get(Bi2tl.SavedState, field);
            try { return v != null ? Convert.ToInt32(v) : 0; } catch { return 0; }
        }

        private static void SetSavedCycle(string field, int dir, int count)
        {
            int next = ((SavedInt(field) + dir) % count + count) % count;
            var type = Reflect.TypeOf(Bi2tl.SavedState, field);
            object value = type != null && type.IsEnum ? Enum.ToObject(type, next) : (object)next;
            Reflect.Set(Bi2tl.SavedState, field, value);
            Reflect.Set(Bi2tl.State, "InputDirty", true);
            Bi2tl.SaveShallow();
        }

        // A shortcut of the mod's own. It polls the keyboard directly, so a key bound here fires
        // wherever the player is, including inside our screens.
        private static void Shortcut(GraphBuilder b, string label, string group)
        {
            Func<object> binding = () => group != null
                ? Reflect.Call(Bi2tl.State, "GetShortcut", Bi2tl.GroupValue(group))
                : Reflect.Call(Bi2tl.State, "GetOpenBuffMenuShortcut");
            Action<object> store = value =>
            {
                if (group != null) Reflect.Call(Bi2tl.State, "SetShortcut", Bi2tl.GroupValue(group), value);
                else Reflect.Call(Bi2tl.State, "SetOpenBuffMenuShortcut", value);
            };
            var type = Reflect.Assembly(Bi2tl.AssemblyName)?.GetType("BuffIt2TheLimit.ShortcutBinding", false);
            string name = Bi2tl.L(label).TrimEnd(':', ' ');
            b.AddItem(ControlId.Structural("bi2tl:set:" + label), new NodeVtable
            {
                ControlType = ControlTypes.KeyBinding,
                Announcements = new List<NodeAnnouncement>
                {
                    GraphNodes.LabelPart(() => name),
                    new NodeAnnouncement(() =>
                    {
                        var current = binding();
                        if (current == null || Reflect.Bool(current, "IsNone")) return Loc.T("value.not_bound");
                        return Reflect.Call(current, "ToDisplayString") as string;
                    }, live: true, kind: AnnouncementKinds.Value),
                },
                SearchText = () => name,
                OnActivate = () => ModUiKeyCaptureScreen.Open(name, (key, ctrl, shift, alt) =>
                {
                    if (type == null) return false;
                    store(Activator.CreateInstance(type, key, ctrl, shift, alt));
                    return true;
                }),
                OnSecondary = () =>
                {
                    if (type != null) store(Activator.CreateInstance(type, KeyCode.None, false, false, false));
                },
            });
        }

        // =====================================================================================
        // Node helpers
        // =====================================================================================

        private static void Describe(NodeVtable vt, string description)
        {
            if (string.IsNullOrEmpty(description)) return;
            var parts = new List<NodeAnnouncement>(vt.Announcements) { GraphNodes.TooltipPart(() => description) };
            vt.Announcements = parts;
            vt.OnTooltip = () => Tts.Speak(description);
        }

        /// <summary>A value with a "less" and a "more" arrow either side in the mod's window:
        /// Left/Right step it. <paramref name="step"/> returns false at a limit.</summary>
        private static NodeVtable Stepper(Func<string> label, Func<string> value, Func<int, bool> step, string description = null)
        {
            var vt = new NodeVtable
            {
                ControlType = ControlTypes.Slider,
                Announcements = new List<NodeAnnouncement>
                {
                    GraphNodes.LabelPart(label),
                    new NodeAnnouncement(value, live: true, kind: AnnouncementKinds.Value),
                },
                SearchText = label,
                StateText = value,
                OnAdjust = (sign, large) =>
                {
                    if (step(sign)) UiSound.Play(Kingmaker.UI.UISoundType.SettingsSliderMove);
                },
            };
            Describe(vt, description);
            return vt;
        }

        /// <summary>A value the mod's window cycles on click: Left/Right go either way round, Enter forward.</summary>
        private static NodeVtable Cycler(Func<string> label, Func<string> value, Action<int> cycle, string description = null)
        {
            var vt = new NodeVtable
            {
                ControlType = ControlTypes.ComboBox,
                Announcements = new List<NodeAnnouncement>
                {
                    GraphNodes.LabelPart(label),
                    new NodeAnnouncement(value, live: true, kind: AnnouncementKinds.Value),
                },
                SearchText = label,
                StateText = value,
                OnAdjust = (sign, large) =>
                {
                    UiSound.Play(Kingmaker.UI.UISoundType.SettingsSliderMove);
                    cycle(sign);
                },
                OnActivate = () =>
                {
                    UiSound.Play(Kingmaker.UI.UISoundType.ButtonClick);
                    cycle(1);
                },
            };
            Describe(vt, description);
            return vt;
        }
    }
}
