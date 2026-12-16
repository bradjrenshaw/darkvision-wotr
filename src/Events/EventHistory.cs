using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Kingmaker.UI.Models.Log.CombatLog_ThreadSystem; // CombatLogMessage
using Kingmaker.UI.MVVM._VM.Tooltip.Templates;         // TooltipTemplateSimple
using Owlcat.Runtime.UI.Tooltips;                      // TooltipBaseTemplate
using WrathAccess.Events.Grouping;

namespace WrathAccess.Events
{
    /// <summary>A line of the game's log whose hover text breaks a roll down.</summary>
    internal sealed class Breakdown
    {
        public Func<CombatLogMessage> Line;
        /// <summary>Its first line is the sum of all the others (damage).</summary>
        public bool Nested;
    }

    /// <summary>One line of the history, with what it opens up to. Text only: an old entry must not
    /// keep creatures of an area long gone alive.</summary>
    internal sealed class HistoryNode
    {
        public string Text;
        public List<HistoryNode> Children = new List<HistoryNode>();
        /// <summary>What it is about (a spell, a condition), for Space; null = nothing. Dropped when the
        /// area unloads, as it does hold on to the game's objects.</summary>
        public Func<TooltipBaseTemplate> Tooltip;
        /// <summary>The screen's control for it, made once (the history is rebuilt every frame while open).</summary>
        public object Control;
        /// <summary>The game's breakdowns of the rolls behind it, not written out yet.</summary>
        public List<Breakdown> Breakdowns;

        public HistoryNode(string text) { Text = text; }
    }

    /// <summary>
    /// One record of what happened, whatever any overlay chose to speak (global on purpose). Holds
    /// every finished action the player could perceive, with its steps, the game's own breakdown of
    /// each roll, whether it was spoken and, if not, why. Read by the history screen
    /// (<see cref="WrathAccess.Screens.EventHistoryScreen"/>) and the dev server's /events route.
    /// </summary>
    internal static class EventHistory
    {
        internal sealed class Entry
        {
            public long Id;
            public int Frame;
            public int State;
            public string Type, Category, Bucket;
            /// <summary>Why it was not spoken: the end of a "history.silent." key.</summary>
            public string Reason;
            public bool Spoken;
            public int Count;
            public HistoryNode Node;
        }

        private const int Cap = 1000;
        private static readonly List<Entry> _entries = new List<Entry>(Cap);
        private static long _lastId;

        public static IReadOnlyList<Entry> Entries => _entries;
        /// <summary>Changes whenever the list does.</summary>
        public static int Version { get; private set; }

        public static void Clear()
        {
            _entries.Clear();
            _unread.Clear();
            Version++;
        }

        public static void Add(EventType type, string bucket, HistoryNode node, bool spoken, string reason, int count)
        {
            if (_entries.Count >= Cap) _entries.RemoveRange(0, Cap / 10);
            if (!spoken) node.Children.Add(new HistoryNode(Loc.T("history.silent." + reason)));
            _entries.Add(new Entry
            {
                Id = ++_lastId,
                Frame = UnityEngine.Time.frameCount,
                State = EventSettings.CurrentState(),
                Type = type?.Id, Category = type?.Category, Bucket = bucket,
                Node = node, Spoken = spoken, Reason = reason, Count = count,
            });
            Enqueue(node);
            Version++;
        }

        // ---- the game's breakdowns ----

        // Writing one out is work (the game does the same for its own log), so it is spread over the
        // following frames instead of adding to the one a Fireball lands in. Not left until someone asks:
        // by then the creatures and buffs behind the roll may be gone.
        private static readonly Queue<HistoryNode> _unread = new Queue<HistoryNode>();

        private static void Enqueue(HistoryNode node)
        {
            if (node.Breakdowns != null) _unread.Enqueue(node);
            foreach (var child in node.Children) Enqueue(child);
        }

        public static void Tick() => Read(2);

        /// <summary>The screen is open: everything has to be there to be opened.</summary>
        public static void ReadAll() => Read(int.MaxValue);

        private static void Read(int most)
        {
            while (most-- > 0 && _unread.Count > 0)
            {
                var node = _unread.Dequeue();
                var lines = new List<HistoryNode>();
                foreach (var breakdown in node.Breakdowns)
                {
                    try
                    {
                        // The text a sighted player gets by pointing at the line in the game's log.
                        var tip = breakdown.Line()?.Tooltip as TooltipTemplateSimple;
                        var outline = Outline.Parse(tip?.Description, Clean);
                        if (breakdown.Nested) Outline.Nest(outline); else Outline.Gather(outline);
                        Convert(outline, lines);
                    }
                    catch (Exception ex) { Main.Log?.Warning("[events] breakdown: " + ex.Message); }
                }
                node.Breakdowns = null;
                node.Children.InsertRange(0, lines);
            }
        }

        private static void Convert(List<OutlineLine> from, List<HistoryNode> to)
        {
            foreach (var line in from)
            {
                var node = new HistoryNode(line.Text);
                Convert(line.Children, node.Children);
                to.Add(node);
            }
        }

        // The game writes penalties with a dash, which screen readers pass over.
        private static readonly Regex Minus = new Regex("[\u2012\u2013\u2212](?=\\d)");
        private static string Clean(string line) => Minus.Replace(TextUtil.StripRichText(line) ?? "", "-");

        /// <summary>The area is unloading: let go of the game's objects. The text stays.</summary>
        public static void Detach()
        {
            ReadAll();
            foreach (var e in _entries) Detach(e.Node);
        }

        private static void Detach(HistoryNode node)
        {
            node.Tooltip = null;
            node.Control = null;
            foreach (var child in node.Children) Detach(child);
        }

        // ---- dev tooling ----

        /// <summary>The newest <paramref name="max"/> entries, oldest first, one per line, or with
        /// everything under them.</summary>
        public static string Dump(int max, bool tree = false)
        {
            if (tree) ReadAll();
            var sb = new StringBuilder();
            int from = Math.Max(0, _entries.Count - Math.Max(1, max));
            for (int i = from; i < _entries.Count; i++)
            {
                var e = _entries[i];
                sb.Append("f=").Append(e.Frame).Append(' ').Append(EventSettings.States[e.State]).Append(' ')
                  .Append(e.Category).Append('/').Append(e.Type).Append(' ').Append(e.Bucket)
                  .Append(e.Count > 1 ? " x" + e.Count : "")
                  .Append(e.Spoken ? " SPOKEN" : " silent (" + e.Reason + ")")
                  .Append(": ").Append(e.Node.Text).Append(e.Node.Tooltip != null && tree ? " [tooltip]" : "").Append('\n');
                if (tree) Dump(sb, e.Node, "    ");
            }
            return sb.Length == 0 ? "(no events yet)\n" : sb.ToString();
        }

        private static void Dump(StringBuilder sb, HistoryNode node, string pad)
        {
            foreach (var child in node.Children)
            {
                sb.Append(pad).Append(child.Text).Append(child.Tooltip != null ? " [tooltip]" : "").Append('\n');
                Dump(sb, child, pad + "    ");
            }
        }
    }
}
