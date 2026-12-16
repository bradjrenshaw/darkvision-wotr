using System;
using System.Collections.Generic;
using WrathAccess.Settings;
using WrathAccess.Speech;

namespace WrathAccess.Events
{
    /// <summary>What the settings say about one event, in the current game state.</summary>
    internal struct EventPolicy
    {
        public bool Announce;
        public string ConfigId;
        public bool Positional;
        public int MaxDistanceFeet; // 0 = unlimited
        public EventPriority Priority;
    }

    /// <summary>
    /// The events settings TREE (one per overlay that customizes events, plus the shared defaults; see
    /// <see cref="WrathAccess.Exploration.Overlays.EventsSystem"/>) and the lookup that turns it into a
    /// decision. docs/design/events-system.md, section 4.7.
    ///
    /// Three levels, each with its own per-game-state overrides sitting beside it:
    /// <code>
    ///   sources.&lt;bucket&gt;                          the basic settings: always have a value
    ///   sources.states.&lt;state&gt;.&lt;bucket&gt;           ... for one game state
    ///   categories.&lt;cat&gt;.&lt;bucket&gt;                 one kind of event
    ///   categories.&lt;cat&gt;.states.&lt;state&gt;.&lt;bucket&gt;
    ///   events.&lt;cat&gt;.&lt;type&gt;.&lt;bucket&gt;            one individual event
    ///   events.&lt;cat&gt;.&lt;type&gt;.states.&lt;state&gt;.&lt;bucket&gt;
    /// </code>
    /// A BUCKET is who the event is about: party, enemy, neutral, "unitless" (one of our events that
    /// concerns no creature) or "text" (a line from the game's log). Every setting above the basic
    /// sources is "follow" until changed. What an event in game state G uses, most specific first:
    /// the event in G, the event, its category in G, its category, the source in G, the source.
    /// Priority follows the same order without the source level (it belongs to the category), and so
    /// does DETAIL (how much of a grouped action is spoken), which exists only where a category has
    /// such actions. Some defaults differ by game state. Real time gets the shorter form and turn-based
    /// the fuller one: detail is minimal in real-time combat and detailed (everyone by name) in
    /// turn-based combat except for attacks, and a full attack is reported as one total except in
    /// turn-based combat, where each attack is. And neutrals are heard from further off in a fight.
    /// </summary>
    internal static class EventSettings
    {
        public static readonly string[] States = { "out_of_combat", "real_time", "turn_based" };
        private static readonly string[] StateLabels = { "Out of combat", "Real-time combat", "Turn-based combat" };

        private static readonly List<Choice> PriorityChoices = new List<Choice>
        {
            new Choice("urgent", "Urgent", "events.priority.urgent"),
            new Choice("normal", "Normal", "events.priority.normal"),
            new Choice("ambient", "Ambient", "events.priority.ambient"),
        };

        private static readonly List<Choice> DetailChoices = new List<Choice>
        {
            new Choice("minimal", "Minimal", "events.detail.minimal"),
            new Choice("summary", "Summary", "events.detail.summary"),
            new Choice("detailed", "Detailed, with names", "events.detail.detailed"),
            new Choice("full", "Full, with rolls", "events.detail.full"),
        };

        private static readonly List<Choice> FullAttackChoices = new List<Choice>
        {
            new Choice("total", "One total per target", "events.full_attack.total"),
            new Choice("each", "Each attack", "events.full_attack.each"),
            new Choice("each_total", "Each attack, then the total", "events.full_attack.each_total"),
        };

        private static readonly List<Choice> CastChoices = new List<Choice>
        {
            new Choice("start", "When casting begins", "events.cast_when.start"),
            new Choice("effect", "When it takes effect", "events.cast_when.effect"),
        };

        // ---- building ----

        /// <summary>Add the whole events schema to <paramref name="root"/> (the shared defaults, or one
        /// overlay's own copy).</summary>
        public static void Build(CategorySetting root)
        {
            root.Add(new BoolSetting("voiced", "Read lines the game voices aloud", true, "events.voiced"));

            // 1. By source: the basic settings, then the same per game state.
            var sources = new CategorySetting("sources", "By source", localizationKey: "events.sources");
            root.Add(sources);
            foreach (var bucket in EventTypes.Buckets)
            {
                var node = BucketNode(sources, bucket);
                node.Add(new BoolSetting("announce", "Announce", true, "event.enabled"));
                node.Add(new ChoiceSetting("speech_config", "Speech configuration", () => ConfigChoices(), "default", "event.speech_config") { LenientLoad = true });
                if (!Creature(bucket)) continue;
                node.Add(new BoolSetting("positional", "Positional audio", true, "event.positional"));
                // Party events are always relevant; enemies get combat range; neutrals default
                // tight (a whole distant crowd's buffs and heals at once was pure noise).
                node.Add(new IntSetting("max_distance", "Maximum distance",
                    bucket == "enemy" ? 120 : bucket == "neutral" ? 60 : 0, 0, 300, 10, "event.max_distance"));
            }
            var sourceStates = StatesNode(sources);
            for (int i = 0; i < States.Length; i++)
                foreach (var bucket in EventTypes.Buckets)
                    AddFollowing(BucketNode(sourceStates[i], bucket), bucket, null, sources.Get<CategorySetting>(bucket),
                        // In a fight a neutral may be someone you are protecting: heard as far as an enemy.
                        bucket == "neutral" && States[i] != "out_of_combat" ? 120 : (int?)null);

            // 2. By kind of event: each category follows the sources.
            var categories = new CategorySetting("categories", "By kind of event", localizationKey: "events.categories");
            root.Add(categories);
            // 3. Individual events (grouped by their category): each follows its category.
            var events = new CategorySetting("events", "Individual events", localizationKey: "events.types");
            root.Add(events);

            foreach (var category in EventTypes.Categories)
            {
                if (category.Types.Count == 0) continue;
                var cat = new CategorySetting(category.Id, category.Label, localizationKey: "events.category." + category.Id);
                categories.Add(cat);
                var basePriority = new ChoiceSetting("priority", "Priority", PriorityChoices,
                    category.Priority.ToString().ToLowerInvariant(), "events.priority");
                cat.Add(basePriority);
                var buckets = EventTypes.BucketsOf(category);
                // The buckets in which this category has something to say at several levels.
                var detailed = new HashSet<string>();
                foreach (var type in category.Types)
                    if (type.HasDetail) detailed.UnionWith(BucketsOf(type));
                foreach (var bucket in buckets)
                {
                    var node = BucketNode(cat, bucket);
                    AddFollowing(node, bucket, null, sources.Get<CategorySetting>(bucket));
                    if (detailed.Contains(bucket))
                        node.Add(new ChoiceSetting("detail", "Detail", DetailChoices, "summary", "events.detail"));
                }
                // A choice only this category has, with its default per game state below.
                ChoiceSetting own = null;
                string ownState = null, ownDefault = null;
                if (category.Id == "attacks")
                {
                    own = new ChoiceSetting("full_attack", "Full attacks", FullAttackChoices, "total", "events.full_attack");
                    ownState = "turn_based"; ownDefault = "each";
                }
                else if (category.Id == "spells")
                {
                    // In real time the warning is the point: a second or two before it goes off.
                    own = new ChoiceSetting("cast_when", "Casting is announced", CastChoices, "effect", "events.cast_when");
                    ownState = "real_time"; ownDefault = "start";
                }
                if (own != null) cat.Add(own);

                // Lines that arrive in a burst: all of them, or one summary line.
                var seen = new HashSet<string>();
                foreach (var type in category.Types)
                    if (type.Burst != null && seen.Add(type.Burst))
                        cat.Add(new BoolSetting("summarize_" + type.Burst, "Summarize " + type.Burst, false, "events.summarize." + type.Burst));

                var catStates = StatesNode(cat);
                var statePriority = new NullableChoiceSetting[States.Length];
                for (int i = 0; i < States.Length; i++)
                {
                    var p = new NullableChoiceSetting("priority", "Priority", PriorityChoices, localizationKey: "events.priority");
                    p.ResolveInherited = () => basePriority.ValueId;
                    catStates[i].Add(p);
                    statePriority[i] = p;
                    foreach (var bucket in buckets)
                    {
                        var node = BucketNode(catStates[i], bucket);
                        AddFollowing(node, bucket, cat.Get<CategorySetting>(bucket), sourceStates[i].Get<CategorySetting>(bucket));
                        if (detailed.Contains(bucket))
                            AddDetail(node, DefaultDetail(category.Id, States[i]), null, cat.Get<CategorySetting>(bucket));
                    }
                    if (own != null)
                    {
                        bool attacks = category.Id == "attacks";
                        var f = new NullableChoiceSetting(attacks ? "full_attack" : "cast_when",
                            attacks ? "Full attacks" : "Casting is announced", attacks ? FullAttackChoices : CastChoices,
                            States[i] == ownState ? ownDefault : null, localizationKey: attacks ? "events.full_attack" : "events.cast_when");
                        var whole = own;
                        f.ResolveInherited = () => whole.ValueId;
                        catStates[i].Add(f);
                    }
                }

                var group = new CategorySetting(category.Id, category.Label, localizationKey: "events.category." + category.Id);
                events.Add(group);
                foreach (var type in category.Types)
                {
                    var ev = new CategorySetting(type.Id, type.Label, localizationKey: type.LabelKey);
                    group.Add(ev);
                    var typeBuckets = BucketsOf(type);

                    var evPriority = new NullableChoiceSetting("priority", "Priority", PriorityChoices, localizationKey: "events.priority");
                    evPriority.ResolveInherited = () => basePriority.ValueId;
                    ev.Add(evPriority);
                    foreach (var bucket in typeBuckets)
                    {
                        var node = BucketNode(ev, bucket);
                        node.Inline = typeBuckets.Count == 1; // one bucket: its settings sit directly in the event
                        AddFollowing(node, bucket, null, cat.Get<CategorySetting>(bucket));
                        if (type.HasDetail) AddDetail(node, null, null, cat.Get<CategorySetting>(bucket));
                    }

                    var evStates = StatesNode(ev);
                    for (int i = 0; i < States.Length; i++)
                    {
                        var sp = statePriority[i];
                        var p = new NullableChoiceSetting("priority", "Priority", PriorityChoices, localizationKey: "events.priority");
                        p.ResolveInherited = () => evPriority.IsOverridden ? evPriority.LocalValue : sp.EffectiveId;
                        evStates[i].Add(p);
                        foreach (var bucket in typeBuckets)
                        {
                            var node = BucketNode(evStates[i], bucket);
                            node.Inline = typeBuckets.Count == 1;
                            AddFollowing(node, bucket, ev.Get<CategorySetting>(bucket), catStates[i].Get<CategorySetting>(bucket));
                            if (type.HasDetail) AddDetail(node, null, ev.Get<CategorySetting>(bucket), catStates[i].Get<CategorySetting>(bucket));
                        }
                    }
                }
            }
        }

        // Real time keeps it short; turn-based has the time to name everyone a spell touched. Attacks
        // already name both sides, so more detail there (weapons, why it missed) is left to choice.
        private static string DefaultDetail(string category, string state)
            => state == "real_time" ? "minimal" : state == "turn_based" && category != "attacks" ? "detailed" : null;

        private static bool Creature(string bucket) => bucket == "party" || bucket == "enemy" || bucket == "neutral";

        private static List<string> BucketsOf(EventType type)
        {
            var list = new List<string>();
            if (type.Text) { list.Add("text"); return list; }
            if (type.Sources == EventSources.None) { list.Add("unitless"); return list; }
            if ((type.Sources & EventSources.Party) != 0) list.Add("party");
            if ((type.Sources & EventSources.Enemy) != 0) list.Add("enemy");
            if ((type.Sources & EventSources.Neutral) != 0) list.Add("neutral");
            return list;
        }

        private static CategorySetting BucketNode(CategorySetting into, string bucket)
        {
            var node = new CategorySetting(bucket, bucket, localizationKey: "source." + bucket);
            into.Add(node);
            return node;
        }

        // The "By game state" group that sits at the bottom of a level, with one node per state.
        private static CategorySetting[] StatesNode(CategorySetting into)
        {
            var states = new CategorySetting("states", "By game state", localizationKey: "events.states");
            into.Add(states);
            var nodes = new CategorySetting[States.Length];
            for (int i = 0; i < States.Length; i++)
            {
                nodes[i] = new CategorySetting(States[i], StateLabels[i], localizationKey: "events.state." + States[i]);
                states.Add(nodes[i]);
            }
            return nodes;
        }

        // One bucket's settings as "follow" settings. What they follow: the same bucket in
        // <paramref name="first"/> when that one was changed (the state-less copy of this node, for a
        // state node), otherwise <paramref name="otherwise"/> (the next level down).
        private static void AddFollowing(CategorySetting node, string bucket, CategorySetting first, CategorySetting otherwise,
            int? distanceDefault = null)
        {
            var announce = new NullableBoolSetting("announce", "Announce", null, "event.enabled");
            announce.ResolveInherited = () => Changed(first, "announce") ? BoolOf(first, "announce") : BoolOf(otherwise, "announce");
            node.Add(announce);

            var config = new NullableChoiceSetting("speech_config", "Speech configuration", () => ConfigChoices(), localizationKey: "event.speech_config") { LenientLoad = true };
            config.ResolveInherited = () => Changed(first, "speech_config") ? ConfigOf(first) : ConfigOf(otherwise);
            node.Add(config);

            if (!Creature(bucket)) return;
            var positional = new NullableBoolSetting("positional", "Positional audio", null, "event.positional");
            positional.ResolveInherited = () => Changed(first, "positional") ? BoolOf(first, "positional") : BoolOf(otherwise, "positional");
            node.Add(positional);

            var distance = new NullableIntSetting("max_distance", "Maximum distance", null, 0, 300, 10, "event.max_distance", distanceDefault);
            distance.ResolveInherited = () => Changed(first, "max_distance") ? IntOf(first, "max_distance") : IntOf(otherwise, "max_distance");
            node.Add(distance);
        }

        // The detail of a grouped action, following like the rest: the same bucket in
        // <paramref name="first"/> when that was changed, otherwise <paramref name="otherwise"/>.
        private static void AddDetail(CategorySetting node, string defaultId, CategorySetting first, CategorySetting otherwise)
        {
            var detail = new NullableChoiceSetting("detail", "Detail", DetailChoices, defaultId, localizationKey: "events.detail");
            detail.ResolveInherited = () => Changed(first, "detail") ? DetailOf(first) : DetailOf(otherwise);
            node.Add(detail);
        }

        private static string DetailOf(CategorySetting src)
        {
            var s = src?.GetByKey("detail");
            if (s is ChoiceSetting c) return c.ValueId;
            if (s is NullableChoiceSetting nc) return nc.EffectiveId;
            return "summary";
        }

        private static bool Changed(CategorySetting node, string key)
            => node?.GetByKey(key) is INullableSetting n && n.IsOverridden;

        private static bool BoolOf(CategorySetting src, string key)
        {
            var s = src?.GetByKey(key);
            if (s is BoolSetting b) return b.Get();
            if (s is NullableBoolSetting nb) return nb.Resolved;
            return true;
        }

        private static int IntOf(CategorySetting src, string key)
        {
            var s = src?.GetByKey(key);
            if (s is IntSetting i) return i.Get();
            if (s is NullableIntSetting ni) return ni.Resolved;
            return 0;
        }

        private static string ConfigOf(CategorySetting src)
        {
            var s = src?.GetByKey("speech_config");
            if (s is ChoiceSetting c) return c.ValueId;
            if (s is NullableChoiceSetting nc) return nc.EffectiveId;
            return "default";
        }

        // Default + the user's additional speech configs, read live (configs added or removed at
        // runtime show up the next time a dropdown opens).
        private static List<Choice> ConfigChoices()
        {
            var choices = new List<Choice> { new Choice("default", "Default", "event.config_default") };
            foreach (var id in SpeechConfigRegistry.Ids())
                choices.Add(new Choice(id, SpeechConfigRegistry.Name(id)));
            return choices;
        }

        // ---- reading ----

        // The settings one event reads: its own node for one game state, whose "follow" chain
        // already runs down through the event, the category and the source.
        private sealed class Slot
        {
            public NullableBoolSetting Announce, Positional;
            public NullableChoiceSetting Config, Priority, Detail;
            public NullableIntSetting MaxDistance;
        }

        private struct SlotKey : IEquatable<SlotKey>
        {
            public EventType Type; public string Bucket; public int State;
            public bool Equals(SlotKey o) => ReferenceEquals(Type, o.Type) && State == o.State && Bucket == o.Bucket;
            public override bool Equals(object o) => o is SlotKey k && Equals(k);
            public override int GetHashCode() => ((Type?.GetHashCode() ?? 0) * 397) ^ (Bucket?.GetHashCode() ?? 0) ^ State;
        }

        // Per tree: the settings an event reads, found once. Trees are replaced, never edited in
        // shape, so an entry stays right for as long as its tree is in use.
        private static readonly Dictionary<CategorySetting, Dictionary<SlotKey, Slot>> _slots
            = new Dictionary<CategorySetting, Dictionary<SlotKey, Slot>>();

        /// <summary>Same-image reload: forget the trees of the previous run.</summary>
        public static void Reset() { _slots.Clear(); EventPresets.Reset(); }

        /// <summary>The decision for one event type in one bucket and state, from one events tree.</summary>
        public static EventPolicy Resolve(CategorySetting tree, EventType type, string bucket, int state)
        {
            var p = new EventPolicy { Announce = true, ConfigId = "default", Positional = false, MaxDistanceFeet = 0, Priority = EventPriority.Normal };
            if (tree == null || type == null) return p;
            var slot = SlotFor(tree, type, bucket, state);
            p.Announce = slot.Announce == null || slot.Announce.Resolved;
            p.ConfigId = slot.Config?.EffectiveId ?? "default";
            p.Positional = slot.Positional != null && slot.Positional.Resolved;
            p.MaxDistanceFeet = slot.MaxDistance != null ? slot.MaxDistance.Resolved : 0;
            switch (slot.Priority?.EffectiveId)
            {
                case "urgent": p.Priority = EventPriority.Urgent; break;
                case "ambient": p.Priority = EventPriority.Ambient; break;
                default: p.Priority = EventPriority.Normal; break;
            }
            return p;
        }

        /// <summary>One individual event's node in the tree (its base settings; "states" beneath).</summary>
        public static CategorySetting EventNode(CategorySetting tree, EventType type)
            => tree?.Get<CategorySetting>("events")?.Get<CategorySetting>(type.Category)?.Get<CategorySetting>(type.Id);

        private static Slot SlotFor(CategorySetting tree, EventType type, string bucket, int state)
        {
            if (!_slots.TryGetValue(tree, out var map))
                _slots[tree] = map = new Dictionary<SlotKey, Slot>();
            var key = new SlotKey { Type = type, Bucket = bucket, State = state };
            if (map.TryGetValue(key, out var slot)) return slot;

            slot = new Slot();
            var st = EventNode(tree, type)?.Get<CategorySetting>("states")?.Get<CategorySetting>(States[state]);
            var b = st?.Get<CategorySetting>(bucket);
            slot.Priority = st?.Get<NullableChoiceSetting>("priority");
            slot.Announce = b?.Get<NullableBoolSetting>("announce");
            slot.Config = b?.Get<NullableChoiceSetting>("speech_config");
            slot.Positional = b?.Get<NullableBoolSetting>("positional");
            slot.MaxDistance = b?.Get<NullableIntSetting>("max_distance");
            slot.Detail = b?.Get<NullableChoiceSetting>("detail");
            if (b == null)
                Main.Log?.Warning("[events] no settings for " + type.Id + " / " + bucket + " / " + States[state]);
            map[key] = slot;
            return slot;
        }

        /// <summary>How much of a grouped action of this type is spoken, for this bucket and state.</summary>
        public static EventDetail Detail(CategorySetting tree, EventType type, string bucket, int state)
        {
            if (tree == null || type == null) return EventDetail.Summary;
            switch (SlotFor(tree, type, bucket, state).Detail?.EffectiveId)
            {
                case "minimal": return EventDetail.Minimal;
                case "detailed": return EventDetail.Detailed;
                case "full": return EventDetail.Full;
                default: return EventDetail.Summary;
            }
        }

        /// <summary>How a full attack is reported in this state: "total", "each" or "each_total".</summary>
        public static string FullAttack(CategorySetting tree, int state) => CategoryChoice(tree, "attacks", "full_attack", state) ?? "total";

        /// <summary>When casting a spell or using an ability is announced: "start" or "effect".</summary>
        public static string CastWhen(CategorySetting tree, int state) => CategoryChoice(tree, "spells", "cast_when", state) ?? "effect";

        private static string CategoryChoice(CategorySetting tree, string category, string key, int state)
        {
            var node = tree?.Get<CategorySetting>("categories")?.Get<CategorySetting>(category);
            var inState = node?.Get<CategorySetting>("states")?.Get<CategorySetting>(States[state])?.Get<NullableChoiceSetting>(key);
            return inState?.EffectiveId ?? node?.Get<ChoiceSetting>(key)?.ValueId;
        }

        /// <summary>Speak voice-acted lines as well as the game playing them aloud?</summary>
        public static bool ReadVoiced(CategorySetting tree)
            => tree?.Get<BoolSetting>("voiced")?.Get() ?? true;

        /// <summary>One summary line for a burst, not every line in it?</summary>
        public static bool Summarize(CategorySetting tree, string category, string burst)
            => tree?.Get<CategorySetting>("categories")?.Get<CategorySetting>(category)
                   ?.Get<BoolSetting>("summarize_" + burst)?.Get() ?? false;

        /// <summary>Which game state applies now: 0 out of combat, 1 real-time combat, 2 turn-based.</summary>
        public static int CurrentState()
        {
            try
            {
                var player = Kingmaker.Game.Instance?.Player;
                if (player == null || !player.IsInCombat) return 0;
                return global::TurnBased.Controllers.CombatController.IsInTurnBasedCombat() ? 2 : 1;
            }
            catch { return 0; }
        }
    }
}
