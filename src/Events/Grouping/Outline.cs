using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace WrathAccess.Events.Grouping
{
    /// <summary>One line of an outline, with the lines that belong under it.</summary>
    public sealed class OutlineLine
    {
        public string Text;
        public List<OutlineLine> Children = new List<OutlineLine>();
        /// <summary>The bold first line of a block.</summary>
        public bool Heading;
    }

    /// <summary>
    /// Turns the game's roll breakdowns (the text its combat log shows on hover) into a tree. They are
    /// laid out for the eye in two ways, and both become levels: lines indented under the line they
    /// explain (four spaces or a tab each), and blocks set apart by blank lines whose first line is
    /// bold ("Attack Bonus: +13" above its modifiers). BCL-only, so the tests can run it.
    /// </summary>
    public static class Outline
    {
        private const int Step = 4;

        /// <param name="text">The game's text, markup included (the bold headings are told by it).</param>
        /// <param name="clean">Makes a line speakable: no markup, no stray spaces.</param>
        public static List<OutlineLine> Parse(string text, Func<string, string> clean)
        {
            var roots = new List<OutlineLine>();
            if (string.IsNullOrEmpty(text)) return roots;

            // The lines still open for children, by depth.
            var open = new List<KeyValuePair<int, OutlineLine>>();
            OutlineLine heading = null;
            bool blockStart = true;
            foreach (var raw in text.Replace("\r", "").Split('\n'))
            {
                string line = clean(raw);
                if (string.IsNullOrWhiteSpace(line)) { blockStart = true; heading = null; open.Clear(); continue; }

                var node = new OutlineLine { Text = line };
                int depth = Depth(raw);
                while (open.Count > 0 && open[open.Count - 1].Key >= depth) open.RemoveAt(open.Count - 1);
                if (open.Count > 0) open[open.Count - 1].Value.Children.Add(node);
                else if (heading != null) heading.Children.Add(node);
                else roots.Add(node);

                if (blockStart && depth == 0 && Bold(raw)) { heading = node; node.Heading = true; }
                else open.Add(new KeyValuePair<int, OutlineLine>(depth, node));
                blockStart = false;
            }
            return roots;
        }

        private static readonly Regex LastNumber = new Regex(@"([+-]?)(\d+)(\s*\([^()]*\))?\s*$");
        private static readonly Regex RollModifier = new Regex(@"([+-]?\d+)\s*\)\s*$");
        private static readonly Regex Plain = new Regex(@"(?<![\d+-])(\d+)\s*$");

        /// <summary>
        /// The game sums a roll up first ("Attack result: 14 (roll: 8 + modifiers: 6)", "Target's Armor
        /// Class: 21") and explains the sums in blocks further down ("Attack Bonus: +6", "Armor Class: 21").
        /// Put each explanation under the sum it explains, and drop its heading, which says the same
        /// again. They are matched by their numbers, as the words differ by language: a signed heading
        /// is the modifier of a roll, an unsigned one a value of its own. One that matches nothing stays.
        /// </summary>
        public static void Gather(List<OutlineLine> lines)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                var heading = lines[i];
                if (!heading.Heading || heading.Children.Count == 0) continue;
                var value = LastNumber.Match(heading.Text);
                if (!value.Success) continue;
                bool signed = value.Groups[1].Length > 0;
                int number = int.Parse(value.Groups[1].Value.TrimStart('+') + value.Groups[2].Value);

                OutlineLine sum = null;
                for (int j = 0; j < i && sum == null; j++) // the first: a critical's confirming roll has the same bonus
                {
                    if (lines[j].Heading || lines[j].Children.Count > 0) continue;
                    var m = (signed ? RollModifier : Plain).Match(lines[j].Text);
                    if (m.Success && int.Parse(m.Groups[1].Value) == number) sum = lines[j];
                }
                if (sum == null) continue;
                sum.Text += value.Groups[3].Value; // "(Flat-footed)" is only said in the heading
                sum.Children = heading.Children;
                lines.RemoveAt(i--);
            }
        }

        /// <summary>Damage: the sum comes first and all the rest explains it. With one kind of damage the
        /// two are one line: "Damage result: 1d8 + 5 = 6 Slashing".</summary>
        public static void Nest(List<OutlineLine> lines)
        {
            if (lines.Count < 2) return;
            var sum = lines[0];
            var rest = lines.GetRange(1, lines.Count - 1);
            lines.RemoveRange(1, lines.Count - 1);
            var value = Plain.Match(sum.Text);
            if (rest.Count == 1 && sum.Children.Count == 0 && value.Success)
            {
                sum.Text = sum.Text.Substring(0, value.Index) + rest[0].Text;
                sum.Children = rest[0].Children;
            }
            else sum.Children.AddRange(rest);
        }

        private static int Depth(string line)
        {
            int width = 0;
            foreach (char c in line)
                if (c == ' ') width++;
                else if (c == '\t') width += Step;
                else break;
            return width / Step; // rounded down: the game pads some lines with one space more
        }

        // Wholly bold, not just starting so ("<b>Will</b> saving throw").
        private static bool Bold(string line)
        {
            line = line.Trim();
            return line.StartsWith("<b>", StringComparison.Ordinal) && line.EndsWith("</b>", StringComparison.Ordinal)
                && line.IndexOf("</b>", StringComparison.Ordinal) == line.Length - 4;
        }
    }
}
