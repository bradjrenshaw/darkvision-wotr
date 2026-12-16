#if DEBUG
using System.Collections.Generic;
using System.Text;
using WrathAccess.Events;
using WrathAccess.Settings;

namespace WrathAccess.Dev
{
    /// <summary>
    /// Dev-server check of the event presets (POST presets to /events): on a throwaway copy of the
    /// events settings, every governed option is changed and changed back under every preset, and the
    /// preset must read Custom and then itself again. That is thousands of comparisons on the game's main
    /// thread, so each call does a few seconds' worth and the next goes on from there (the first also says
    /// what each preset speaks). Touches no real setting.
    /// </summary>
    internal static class PresetCheck
    {
        private static int _next;
        private static CategorySetting _tree;

        public static string Run(CategorySetting live)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int at = 0;
            bool first = _next == 0, finished = true;
            var sb = new StringBuilder();
            int custom = EventPresets.Ids.Length;
            sb.Append("the shared events settings read as " + Name(EventPresets.Current(live)));
            ModSettings.Touch(); clock.Restart(); EventPresets.Current(live);
            sb.AppendLine(" (worked out in " + clock.ElapsedMilliseconds + " ms)"); clock.Restart();
            bool made = _tree != null;
            var tree = _tree ?? (_tree = new CategorySetting("check", "check"));
            if (!made) EventSettings.Build(tree);
            for (int i = 0; i < custom; i++)
            {
                EventPresets.Apply(tree, i);
                sb.AppendLine(EventPresets.Ids[i] + ": reads as " + Name(EventPresets.Current(tree)));
                foreach (var s in Leaves(tree))
                {
                    if (at++ < _next) continue;
                    if (clock.ElapsedMilliseconds > 3000) { at--; finished = false; break; }
                    bool own = s.Key == "speech_config" || s.Key == "positional";
                    var before = Token(s);
                    var other = Other(s);
                    if (other == null) continue;
                    s.LoadValue(other); ModSettings.Touch();
                    int changed = EventPresets.Current(tree);
                    s.LoadValue(before); ModSettings.Touch();
                    int back = EventPresets.Current(tree);
                    if (changed != (own ? i : custom) || back != i)
                        sb.AppendLine("  WRONG " + Path(s) + ": changed reads " + Name(changed) + ", back reads " + Name(back));
                }
                if (!finished && !first) break;
                if (!first) continue;
                for (int st = 0; st < EventSettings.States.Length; st++)
                {
                    var off = new List<string>(); var details = new SortedDictionary<string, int>();
                    foreach (var type in EventTypes.All)
                        foreach (var bucket in EventTypes.Buckets)
                        {
                            if (EventSettings.EventNode(tree, type)?.Get<CategorySetting>(bucket) == null) continue;
                            if (!EventSettings.Resolve(tree, type, bucket, st).Announce) { off.Add(type.Id + "/" + bucket); continue; }
                            if (!type.HasDetail) continue;
                            var d = EventSettings.Detail(tree, type, bucket, st).ToString();
                            details.TryGetValue(d, out var n); details[d] = n + 1;
                        }
                    sb.Append("  " + EventSettings.States[st] + ": full attacks " + EventSettings.FullAttack(tree, st)
                        + ", casts " + EventSettings.CastWhen(tree, st) + ", detail");
                    foreach (var d in details) sb.Append(" " + d.Key + " x" + d.Value);
                    foreach (var bucket in new[] { "party", "enemy", "neutral" })
                        sb.Append(", " + bucket + " " + EventSettings.Resolve(tree, EventTypes.Get("attack"), bucket, st).MaxDistanceFeet + " ft");
                    sb.AppendLine(", off: " + (off.Count == 0 ? "nothing" : st == 0 ? string.Join(" ", off) : off.Count.ToString()));
                }
            }
            sb.AppendLine(finished ? "all " + at + " options tried" : "tried up to " + at + ", ask again for more");
            _next = finished ? 0 : at;
            return sb.ToString();
        }

        private static string Name(int i) => i < EventPresets.Ids.Length ? EventPresets.Ids[i] : "custom";

        private static IEnumerable<Setting> Leaves(CategorySetting cat)
        {
            foreach (var c in cat.Children)
                if (c is CategorySetting sub) { foreach (var s in Leaves(sub)) yield return s; }
                else yield return c;
        }

        private static Newtonsoft.Json.Linq.JToken Token(Setting s)
            => s.BoxedValue == null ? Newtonsoft.Json.Linq.JValue.CreateNull() : Newtonsoft.Json.Linq.JToken.FromObject(s.BoxedValue);

        // Some value that is not what it comes to now; null when there is only one.
        private static Newtonsoft.Json.Linq.JToken Other(Setting s)
        {
            switch (s)
            {
                case BoolSetting b: return !b.Get();
                case NullableBoolSetting nb: return !nb.Resolved;
                case IntSetting i: return i.Get() == 100 ? 90 : 100;
                case NullableIntSetting ni: return ni.Resolved == 100 ? 90 : 100;
                case ChoiceSetting c: foreach (var o in c.Choices) if (o.Id != c.ValueId) return o.Id; return null;
                case NullableChoiceSetting nc: foreach (var o in nc.Choices) if (o.Id != nc.EffectiveId) return o.Id; return null;
                default: return null;
            }
        }

        private static string Path(Setting s)
        {
            var path = s.Key;
            for (var p = s.Parent; p != null; p = p.Parent) path = p.Key + "." + path;
            return path;
        }
    }
}
#endif
