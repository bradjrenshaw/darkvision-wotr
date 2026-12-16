using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using WrathAccess.Settings;

namespace WrathAccess.Events
{
    /// <summary>
    /// Named starting points for an events tree: quiet, standard, everything. A preset is not stored
    /// anywhere. Each is a complete events tree of its own, built from the same schema; choosing one
    /// copies its values over, and the preset a tree "is" comes from comparing the two, so changing any
    /// option reads as Custom and changing it back reads as the preset again. What is compared is what
    /// each setting comes to, not whether it is set or follows: the same answer is the same preset.
    ///
    /// A preset says what is announced, when, and in how much detail. How it SOUNDS (the voice, and
    /// whether it comes from its place in the world) is the player's own and belongs to no preset.
    /// </summary>
    internal static class EventPresets
    {
        public static readonly string[] Ids = { "quiet", "standard", "everything" };

        private static readonly HashSet<string> Personal = new HashSet<string> { "speech_config", "positional" };

        // What Quiet leaves out: the bookkeeping of a fight. Everything else stays, because it is the
        // only way to learn of it (loot, experience, checks, barks, the room, a condition ending,
        // a hit on a neutral you are protecting).
        private static readonly HashSet<string> Chatter = new HashSet<string>
        {
            "turn_order", "round_started", "turn_ended",
            "msg_attack_feats", "msg_deflect", "msg_roll_chance", "msg_hit_dice",
            "msg_concentration", "msg_defensive_casting", "msg_kineticist",
            "msg_battle_skip_turns", "msg_battle_postponed_turns", "msg_battle_morale",
        };

        private static CategorySetting[] _trees;

        // The answer per tree, good until any setting changes (the dropdown asks every frame).
        private static readonly Dictionary<CategorySetting, KeyValuePair<int, int>> _current
            = new Dictionary<CategorySetting, KeyValuePair<int, int>>();

        /// <summary>Same-image reload: forget the trees of the previous run.</summary>
        public static void Reset() { _trees = null; _current.Clear(); }

        /// <summary>The preset this events tree matches, as an index into <see cref="Ids"/>; their
        /// number when it matches none (custom).</summary>
        public static int Current(CategorySetting tree)
        {
            if (_current.TryGetValue(tree, out var known) && known.Key == ModSettings.Revision) return known.Value;
            int found = 0;
            while (found < Ids.Length && !Same(Trees[found], tree)) found++;
            _current[tree] = new KeyValuePair<int, int>(ModSettings.Revision, found);
            return found;
        }

        public static void Apply(CategorySetting tree, int preset)
        {
            if (preset < 0 || preset >= Ids.Length) return; // Custom: leave everything as it is
            Copy(Trees[preset], tree);
            ModSettings.MarkDirty();
        }

        private static CategorySetting[] Trees
        {
            get
            {
                if (_trees != null) return _trees;
                var trees = new CategorySetting[Ids.Length];
                for (int i = 0; i < Ids.Length; i++)
                {
                    trees[i] = new CategorySetting(Ids[i], Ids[i]);
                    EventSettings.Build(trees[i]); // standard is the settings as they come
                }
                MakeQuiet(trees[0]);
                Level(trees[2], "detailed", "each");
                return _trees = trees;
            }
        }

        private static void MakeQuiet(CategorySetting tree)
        {
            Level(tree, "minimal", "total");
            foreach (var id in Chatter)
            {
                var type = EventTypes.Get(id);
                if (type == null) { Main.Log?.Warning("[events] the quiet preset names an unknown event: " + id); continue; }
                foreach (var bucket in EventTypes.Buckets)
                    Put(EventSettings.EventNode(tree, type)?.Get<CategorySetting>(bucket)?.GetByKey("announce"), false);
            }
        }

        // The same detail, and full attacks told the same way, in every game state.
        private static void Level(CategorySetting tree, string detail, string fullAttack)
        {
            foreach (var c in tree.Get<CategorySetting>("categories").Children)
            {
                var category = (CategorySetting)c;
                Put(category.GetByKey("full_attack"), fullAttack);
                foreach (var bucket in EventTypes.Buckets)
                    Put(category.Get<CategorySetting>(bucket)?.GetByKey("detail"), detail);
                foreach (var state in EventSettings.States)
                {
                    var node = category.Get<CategorySetting>("states")?.Get<CategorySetting>(state);
                    Follow(node?.GetByKey("full_attack"));
                    foreach (var bucket in EventTypes.Buckets)
                        Follow(node?.Get<CategorySetting>(bucket)?.GetByKey("detail"));
                }
            }
        }

        // LoadValue sets without saving the settings file: these trees are not part of it.
        private static void Put(Setting setting, object value) => setting?.LoadValue(JToken.FromObject(value));

        private static void Follow(Setting setting)
        {
            if (setting is NullableChoiceSetting) Put(setting, "inherit");
        }

        private static bool Same(CategorySetting preset, CategorySetting tree)
        {
            for (int i = 0; i < preset.Children.Count; i++)
            {
                var mine = preset.Children[i];
                if (Personal.Contains(mine.Key)) continue;
                // One schema built both, so the same place holds the same setting (the tree's root
                // has extra ones of its own).
                var theirs = i < tree.Children.Count && tree.Children[i].Key == mine.Key ? tree.Children[i] : tree.GetByKey(mine.Key);
                if (theirs == null) continue;
                if (mine is CategorySetting a)
                {
                    if (theirs is CategorySetting b && !Same(a, b)) return false;
                }
                else if (!Equals(Effective(mine), Effective(theirs))) return false;
            }
            return true;
        }

        private static void Copy(CategorySetting preset, CategorySetting tree)
        {
            foreach (var mine in preset.Children)
            {
                if (Personal.Contains(mine.Key)) continue;
                var theirs = tree.GetByKey(mine.Key);
                if (theirs == null) continue;
                if (mine is CategorySetting a)
                {
                    if (theirs is CategorySetting b) Copy(a, b);
                }
                else theirs.LoadValue(mine.BoxedValue == null ? JValue.CreateNull() : JToken.FromObject(mine.BoxedValue));
            }
        }

        private static object Effective(Setting s)
        {
            switch (s)
            {
                case NullableBoolSetting nb: return nb.Resolved;
                case NullableIntSetting ni: return ni.Resolved;
                case NullableChoiceSetting nc: return nc.EffectiveId;
                default: return s.BoxedValue;
            }
        }
    }
}
