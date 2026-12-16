using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;

namespace WrathAccess.Events
{
    /// <summary>How soon an event is spoken relative to others (docs/design/events-system.md, 4.4).</summary>
    internal enum EventPriority
    {
        /// <summary>Feedback to something the player just did: goes ahead of anything queued.</summary>
        Urgent,
        Normal,
        /// <summary>May be dropped when a lot is being spoken.</summary>
        Ambient,
    }

    /// <summary>A family of events the player configures together (the first settings layer).</summary>
    internal sealed class EventCategory
    {
        public readonly string Id;
        public readonly string Label;
        public readonly EventPriority Priority;
        public readonly List<EventType> Types = new List<EventType>();
        public EventCategory(string id, string label, EventPriority priority) { Id = id; Label = label; Priority = priority; }
    }

    /// <summary>
    /// One kind of event: the unit the settings and the history are keyed by. Either a GAME MESSAGE
    /// (<see cref="Text"/>: a line the game printed to its log, spoken as the game wrote it) or one of
    /// the mod's own structured events (a <see cref="ModEvent"/> class). A family that gets
    /// structured events later retires its game-message type in the same change, so a given kind of
    /// event has one owner.
    /// </summary>
    internal sealed class EventType
    {
        /// <summary>Settings key, unique across all types.</summary>
        public string Id;
        public string Category;
        public string Label;
        /// <summary>Which creature buckets this type can fall in; None = it never concerns one creature.</summary>
        public EventSources Sources;
        /// <summary>A line from the game's log: the "text" bucket, spoken one after another.</summary>
        public bool Text;
        public bool DefaultOn = true;
        /// <summary>Not spoken while one of our own screens covers the game (that screen reads the
        /// same content itself: the dialogue screen its lines, the loot window its items).</summary>
        public bool SilencedWhenCovered;
        /// <summary>Lines of this type can be voice-acted (the "read voiced lines" setting applies).</summary>
        public bool MayBeVoiced;
        /// <summary>Burst group: lines that arrive together with nothing linking them (the items from
        /// one container) are collected and spoken as one.</summary>
        public string Burst;
        /// <summary>The old log reader's group, for the "game message" presets.</summary>
        public string LogGroup;
        /// <summary>A grouped action that can be spoken at several levels of detail.</summary>
        public bool HasDetail;

        public string LabelKey => "events.type." + Id;
    }

    /// <summary>The list of event types (global: the same list whatever any overlay speaks).</summary>
    internal static class EventTypes
    {
        public static readonly string[] Buckets = { "party", "enemy", "neutral", "unitless", "text" };

        private static readonly List<EventCategory> _categories = new List<EventCategory>();
        private static readonly Dictionary<string, EventCategory> _categoryById = new Dictionary<string, EventCategory>();
        private static readonly Dictionary<string, EventType> _byId = new Dictionary<string, EventType>();
        private static readonly Dictionary<string, EventType> _byThread = new Dictionary<string, EventType>();
        private static readonly Dictionary<Type, EventType> _byClass = new Dictionary<Type, EventType>();
        private static EventType _other;
        private static bool _built;

        public static IReadOnlyList<EventCategory> Categories { get { Ensure(); return _categories; } }
        public static EventCategory Category(string id) { Ensure(); _categoryById.TryGetValue(id, out var c); return c; }
        public static EventType Get(string id) { Ensure(); _byId.TryGetValue(id, out var t); return t; }
        public static IEnumerable<EventType> All { get { Ensure(); return _byId.Values; } }

        /// <summary>The type for a line from one of the game's log threads; null = not ours to speak
        /// (the warning thread: warnings arrive from the event bus the moment they are raised).</summary>
        public static EventType ForThread(string threadTypeName)
        {
            Ensure();
            if (threadTypeName == "WarningNotificationLogThread") return null;
            // Army battles keep the game's lines for good: they report whole volleys and units lost.
            if (Retired.Contains(threadTypeName))
                return Kingmaker.Armies.TacticalCombat.TacticalCombatHelper.IsActive ? Get("msg_battle_attacks") : null;
            return _byThread.TryGetValue(threadTypeName, out var t) ? t : _other;
        }

        // Log threads whose family has structured events now: one owner per kind of event, so the
        // game's own line for these is no longer spoken (damage: grouped by attack, spell or effect
        // and attributed; deaths: attached to what caused them; attacks: hit, critical, sneak attack,
        // miss and attack of opportunity are all part of the attack's one line; spells: the cast, then
        // one line for what it did, saves, resistance, healing and conditions included; skill checks:
        // everyone who made the same one; initiative: the turn order; combat starting and ending).
        private static readonly HashSet<string> Retired = new HashSet<string>
        {
            "DamageDealtLogThread", "UnitLifeStateChangedLogThread",
            "AttackLogThread", "ProjectileHitLogThread", "AttackOfOpportunityLogThread",
            "RulebookCastSpellLogThread", "UseAbilityLogThread",
            "RulebookSpellResistanceCheckLogThread", "RulebookSavingThrowLogThread", "UnitEvasionLogThread",
            "RulebookDealStatDamageLogThread", "RulebookDrainEnergyLogThread",
            "HealingLogThread", "RulebookHealStatDamageLogThread", "RulebookHealEnergyDrainLogThread",
            "RulebookCanApplyBuffLogThread",
            "RulebookCombatManeuverLogThread",
            "RollSkillCheckLogThread", "UnitInitiativeLogThread", "PartyCombatLogThread",
        };

        public static EventType ForClass(Type modEventClass)
        {
            Ensure();
            return _byClass.TryGetValue(modEventClass, out var t) ? t : null;
        }

        /// <summary>Which settings bucket an event of this type about this unit falls in.</summary>
        public static string Bucket(EventType type, EventSources source)
            => type.Text ? "text"
             : source == EventSources.Party ? "party"
             : source == EventSources.Enemy ? "enemy"
             : source == EventSources.Neutral ? "neutral"
             : "unitless";

        /// <summary>The buckets a category's types can fall in, in display order.</summary>
        public static List<string> BucketsOf(EventCategory category)
        {
            var have = new HashSet<string>();
            foreach (var t in category.Types)
            {
                if (t.Text) { have.Add("text"); continue; }
                if (t.Sources == EventSources.None) { have.Add("unitless"); continue; }
                if ((t.Sources & EventSources.Party) != 0) have.Add("party");
                if ((t.Sources & EventSources.Enemy) != 0) have.Add("enemy");
                if ((t.Sources & EventSources.Neutral) != 0) have.Add("neutral");
            }
            var list = new List<string>();
            foreach (var b in Buckets) if (have.Contains(b)) list.Add(b);
            return list;
        }

        /// <summary>Same-image reload: build the list afresh.</summary>
        public static void Reset()
        {
            _built = false;
            _categories.Clear(); _categoryById.Clear(); _byId.Clear(); _byThread.Clear(); _byClass.Clear();
            _other = null;
        }

        private static void Ensure()
        {
            if (_built) return;
            _built = true;

            Cat("attacks", "Attacks");
            Cat("spells", "Spells and abilities");
            Cat("damage", "Damage");
            Cat("healing", "Healing");
            Cat("conditions", "Conditions");
            Cat("checks", "Checks");
            Cat("life", "Life and death");
            Cat("combat", "Combat flow");
            Cat("speech", "Speech and narrative");
            Cat("items", "Items and progress");
            Cat("world", "World");
            Cat("crusade", "Crusade");
            Cat("feedback", "Warnings and refusals", EventPriority.Urgent);

            // The mod's own structured events (classes carrying [EventSettings]).
            Type[] types;
            try { types = Assembly.GetExecutingAssembly().GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types; }
            foreach (var t in types)
            {
                if (t == null || t.IsAbstract || !typeof(ModEvent).IsAssignableFrom(t)) continue;
                var attr = t.GetCustomAttribute<EventSettingsAttribute>();
                if (attr == null) continue;
                var type = new EventType
                {
                    Id = ToSnake(StripSuffix(t.Name, "Event")),
                    Category = attr.Category,
                    Label = attr.Label,
                    Sources = attr.Sources,
                    Text = attr.Text,
                    SilencedWhenCovered = attr.SilencedWhenCovered,
                    LogGroup = attr.LogGroup,
                    HasDetail = attr.HasDetail,
                };
                if (Add(type)) _byClass[t] = type;
            }

            // Structured events that are not one class each: the same fact class can be several types
            // (damage by where it came from, a life change by how it ended).
            Structured("attack", "attacks", "Weapon attacks that hit", detail: true);
            Structured("attack_miss", "attacks", "Weapon attacks that miss", detail: true);
            Structured("maneuver", "attacks", "Combat maneuvers", detail: true);
            Structured("spell_result", "spells", "Spell and ability damage", detail: true);
            Structured("spell_miss", "spells", "Spells and abilities that miss", detail: true);
            Structured("cast", "spells", "Casting spells and using abilities");
            Structured("cast_failed", "spells", "Casting that fails or is interrupted");
            Structured("spell_resistance", "spells", "Spell resistance", detail: true);
            Structured("damage", "damage", "Other damage", detail: true);
            Structured("stat_damage", "damage", "Ability damage", detail: true);
            Structured("energy_drain", "damage", "Negative levels", detail: true);
            Structured("heal", "healing", "Healing", detail: true);
            Structured("stat_healed", "healing", "Ability damage healed", detail: true);
            Structured("energy_healed", "healing", "Negative levels removed", detail: true);
            Structured("buff_gained", "conditions", "Condition gained", detail: true);
            Structured("immunity", "conditions", "Immunity", detail: true);
            Structured("save", "checks", "Saving throws", detail: true);
            Structured("unit_death", "life", "Death");
            Structured("unit_unconscious", "life", "Falling unconscious");
            Structured("unit_recovered", "life", "Getting back up");

            // The game's log, one type per log thread. Columns: category, id, label, thread class,
            // old log group. Everything here is silenced while one of our screens covers the game,
            // except where noted below.
            string[,] log =
            {
                { "attacks", "msg_attack_feats", "Feats used in attacks", "RulebookAttackWithWeaponLogThread", "combat" },
                { "attacks", "msg_deflect", "Arrow deflection", "UnitDeflectArrowLogThread", "combat" },
                { "attacks", "msg_roll_chance", "Chance rolls", "RulebookRollChance", "checks" },

                { "spells", "msg_concentration", "Concentration checks", "RulebookCheckConcentration", "magic" },
                { "spells", "msg_defensive_casting", "Casting defensively", "RulebookCastingDefensivelyLogThread", "magic" },
                { "spells", "msg_dispel", "Dispel magic", "RulebookDispellMagicLogThread", "magic" },
                { "spells", "msg_spell_turning", "Spell turning", "SpellTurningLogThread", "magic" },
                { "spells", "msg_kineticist", "Kineticist burn", "KineticistGlobalLogThread", "magic" },

                { "checks", "msg_perception", "Perception", "PerceptionLogThread", "checks" },
                { "checks", "msg_pick_lock", "Pick lock", "PickLockLogThread", "checks" },
                { "checks", "msg_disarm_trap", "Disarm trap", "DisarmTrapLogThread", "checks" },
                { "checks", "msg_skinning", "Skinning", "SkinningRollSkillCheckLogThread", "checks" },
                { "checks", "msg_dialogue_checks", "Dialogue skill checks", "DialogCueLogThread", "dialogue" },

                { "life", "msg_fake_death", "Fake death", "UnitFakeDeathMessageLogThread", "combat" },

                { "combat", "msg_stealth", "Stealth spotted", "UnitInStealthSpottedLogThread", "combat" },
                { "combat", "msg_hit_dice", "Hit dice restrictions", "HitDiceRestrictionLogThread", "combat" },

                { "speech", "msg_barks", "Barks", "BarkLogThread", "dialogue" },
                { "speech", "msg_dialogue_history", "Dialogue history", "DialogHistoryLogThread", "dialogue" },
                { "speech", "msg_dialogue_started", "Dialogue started", "DialogLogThread", "dialogue" },
                { "speech", "msg_alignment", "Alignment shifts", "AlignmentShiftLogThread", "dialogue" },
                { "speech", "msg_narrative", "Narrative messages", "MessageLogThread", "world" },

                { "items", "msg_loot", "Items collected", "ItemsCollectionLogThread", "world" },
                { "items", "msg_equipment", "Equipment changes", "UnitEquipmentLogThread", "world" },
                { "items", "msg_party_xp", "Party experience", "PartyGainExperienceLogThread", "world" },
                { "items", "msg_unit_xp", "Character experience", "UnitGainExperienceLogThread", "world" },
                { "items", "msg_identify", "Item identification", "IdentifyLogThread", "world" },
                { "items", "msg_party_encumbrance", "Party encumbrance", "PartyEncumbranceLogThread", "world" },
                { "items", "msg_unit_encumbrance", "Character encumbrance", "UnitEncumbranceLogThread", "world" },
                { "items", "msg_rest", "Rest", "RestFinishedLogThread", "world" },
                { "items", "msg_time", "Game time", "GameTimeAdvancedLogThread", "world" },
                { "items", "msg_features", "Special features", "SpecialFeatureChangedLogThread", "world" },
                { "items", "msg_location", "Location", "LocationLogThread", "world" },

                { "world", "msg_other", "Other game messages", "", "" },

                { "crusade", "msg_crusade_morale", "Crusade morale", "KingdomMoraleChangeLogThread", "crusade" },
                // No thread of its own: what the retired threads print while a battle is on.
                { "crusade", "msg_battle_attacks", "Battle attacks and damage", "(battle)", "crusade" },
                { "crusade", "msg_battle_turns", "Battle turns", "TacticalCombatTurnLogThread", "crusade" },
                { "crusade", "msg_battle_skip_turns", "Skipped turns", "TacticalCombatSkipTurnLogThread", "crusade" },
                { "crusade", "msg_battle_postponed_turns", "Postponed turns", "TacticalCombatPostponeTurnLogThread", "crusade" },
                { "crusade", "msg_battle_morale", "Battle morale", "TacticalCombatMoraleLogThread", "crusade" },
                { "crusade", "msg_battle_resurrect", "Resurrections", "TacticalCombatResurrectLogThread", "crusade" },
                { "crusade", "msg_battle_deaths", "Unit deaths", "TacticalCombatUnitsDiedThread", "crusade" },

                { "feedback", "msg_restrictions", "Interaction restrictions", "InteractionRestrictionLogThread", "world" },
            };
            for (int i = 0; i < log.GetLength(0); i++)
            {
                var type = new EventType
                {
                    Category = log[i, 0], Id = log[i, 1], Label = log[i, 2], LogGroup = log[i, 4],
                    Text = true, SilencedWhenCovered = true,
                };
                if (!Add(type)) continue;
                if (log[i, 3].Length > 0) _byThread[log[i, 3]] = type; else _other = type;
            }

            // Barks are a character SPEAKING and nothing re-delivers them: camp banter arrives while the
            // rest screen is on top. Location lines arrive exactly when the world map's location panel
            // pops as the covering screen, and are the one line explaining why travel stopped.
            Tune("msg_barks", t => { t.SilencedWhenCovered = false; t.MayBeVoiced = true; });
            Tune("msg_location", t => t.SilencedWhenCovered = false);
            // Things that arrive together with nothing linking them.
            Tune("msg_loot", t => t.Burst = "items");
            Tune("msg_party_xp", t => t.Burst = "experience");
            Tune("msg_unit_xp", t => t.Burst = "experience");
        }

        private static void Cat(string id, string label, EventPriority priority = EventPriority.Normal)
        {
            var c = new EventCategory(id, label, priority);
            _categories.Add(c);
            _categoryById[id] = c;
        }

        private static void Structured(string id, string category, string label, bool detail = false)
            => Add(new EventType { Id = id, Category = category, Label = label, Sources = EventSources.All, HasDetail = detail });

        private static bool Add(EventType type)
        {
            if (!_categoryById.TryGetValue(type.Category ?? "", out var cat))
            {
                Main.Log?.Error("[events] type " + type.Id + " names an unknown category '" + type.Category + "'");
                return false;
            }
            if (_byId.ContainsKey(type.Id))
            {
                Main.Log?.Error("[events] duplicate event type id " + type.Id);
                return false;
            }
            _byId[type.Id] = type;
            cat.Types.Add(type);
            return true;
        }

        private static void Tune(string id, Action<EventType> change)
        {
            if (_byId.TryGetValue(id, out var t)) change(t);
        }

        private static string StripSuffix(string name, string suffix)
            => name.EndsWith(suffix) ? name.Substring(0, name.Length - suffix.Length) : name;

        private static string ToSnake(string pascal)
        {
            var sb = new StringBuilder(pascal.Length + 4);
            for (int i = 0; i < pascal.Length; i++)
            {
                if (i > 0 && char.IsUpper(pascal[i])) sb.Append('_');
                sb.Append(char.ToLowerInvariant(pascal[i]));
            }
            return sb.ToString();
        }
    }
}
