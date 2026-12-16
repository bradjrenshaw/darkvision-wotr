using System.Collections.Generic;

namespace WrathAccess.Events
{
    /// <summary>
    /// What a line of the history opens up to: for an action, each thing it did (each blow of a full
    /// attack; with several creatures, creature by creature), for a skill check everyone who rolled,
    /// for a burst its single lines, and under each the game's breakdown of the roll. A level that
    /// would hold one thing, saying what the line above already said, is left out.
    /// </summary>
    internal static class HistorySteps
    {
        /// <summary>A single event.</summary>
        public static HistoryNode Of(ModEvent e, string text)
        {
            var node = new HistoryNode(text) { Tooltip = e.Tooltip, Breakdowns = e.Breakdowns };
            if (e is SkillCheckEvent check)
            {
                foreach (var roll in check.Rolls)
                    node.Children.Add(new HistoryNode(check.Line(roll, true)) { Breakdowns = roll.Breakdowns });
                Fold(node);
            }
            return node;
        }

        /// <summary>A burst: lines that arrived together.</summary>
        public static HistoryNode Of(List<ModEvent> facts, string text)
        {
            var node = new HistoryNode(text);
            foreach (var f in facts)
            {
                string line = null;
                try { line = f.GetMessage()?.Resolve(); } catch { } // reported where it is spoken
                if (!string.IsNullOrWhiteSpace(line)) node.Children.Add(Of(f, line));
            }
            Fold(node);
            return node;
        }

        /// <summary>An action's line about the creatures of one bucket.</summary>
        public static HistoryNode Of(string text, List<ActionFact> facts, IReadOnlyList<ModEvent> lives)
        {
            var node = new HistoryNode(text);
            var units = new List<object>();
            foreach (var f in facts) if (!units.Contains(f.Target)) units.Add(f.Target);
            foreach (var unit in units)
            {
                var own = facts.FindAll(f => ReferenceEquals(f.Target, unit));
                // A weapon's blows first, then what they caused, as in the spoken line: the game works
                // some of that out before it deals the damage.
                if (own.Exists(f => f is DamageFact d && d.Weapon != null))
                {
                    var caused = own.FindAll(f => !(f is DamageFact));
                    own.RemoveAll(f => !(f is DamageFact));
                    own.AddRange(caused);
                }
                // Several creatures: a level for each, saying all that became of it.
                var under = node;
                if (units.Count > 1)
                {
                    under = new HistoryNode(ActionRenderer.Creature(own, lives));
                    node.Children.Add(under);
                }
                foreach (var f in own)
                    under.Children.Add(new HistoryNode(ActionRenderer.Step(f, true)) { Breakdowns = f.Breakdowns, Tooltip = f.Tooltip });
                if (under != node) Fold(under);
            }
            foreach (var f in facts) if (node.Tooltip == null) node.Tooltip = f.SourceTooltip;
            Fold(node);
            return node;
        }

        // One step: what it opens up to belongs to the line itself.
        private static void Fold(HistoryNode node)
        {
            if (node.Children.Count != 1) return;
            var only = node.Children[0];
            if (only.Breakdowns == null && only.Children.Count == 0 && only.Text != node.Text) return; // a roll with no breakdown
            node.Children = only.Children;
            node.Breakdowns = only.Breakdowns;
            node.Tooltip = only.Tooltip ?? node.Tooltip;
        }
    }
}
