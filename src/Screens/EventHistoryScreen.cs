using System;
using System.Collections.Generic;
using WrathAccess.Events;
using WrathAccess.UI;
using WrathAccess.UI.Graph;

namespace WrathAccess.Screens
{
    /// <summary>
    /// What happened, as the mod tells it (Ctrl+H, or the HUD's windows list): the newest event first,
    /// each opening up to its steps and the game's breakdown of every roll (Right and Left, like any
    /// tree here), and Space on what has a description (a spell, a condition, an item). Holds
    /// everything, spoken or not; a list of filters narrows it to one kind. It is live: new events
    /// arrive above without moving the reader. Beside the log screen, which shows the game's own text.
    /// </summary>
    public sealed class EventHistoryScreen : Screen
    {
        private static bool s_open;
        public static void Open() => s_open = true;
        public static void Close() => s_open = false;
        public static void Toggle() => s_open = !s_open;

        public override string Key => "overlay.eventhistory";
        public override string ScreenName => Loc.T("history.title");
        public override int Layer => 22; // with the log
        public override bool IsActive() => s_open;

        private const int Page = 200;
        private const string All = "all", Spoken = "spoken", Silent = "silent"; // the other filters are category ids

        private bool _priorFocus;
        private string _filter = All;
        private int _most = Page;

        // What is listed, rebuilt only when the history, the filter or the length changes.
        private readonly List<EventHistory.Entry> _shown = new List<EventHistory.Entry>();
        private readonly List<string> _filters = new List<string>();
        private bool _more;
        private int _version = -1;

        // Opens on the newest event: the question is always "what was that just now".
        public override void OnPush()
        {
            _priorFocus = FocusMode.Active;
            FocusMode.Set(true);
            _filter = All;
            _most = Page;
            _version = -1;
        }
        public override void OnPop() { FocusMode.Set(_priorFocus); }

        public override IEnumerable<ElementAction> GetActions()
        {
            yield return new ElementAction(ActionIds.Back, Message.Localized("ui", "action.close"), _ => Close());
        }

        private static string FilterLabel(string filter)
            => filter == All || filter == Spoken || filter == Silent ? Loc.T("history.filter." + filter) : WrathAccess.Localization.LocalizationManager.GetOrDefault("settings", "events.category." + filter, filter);

        private bool Passes(EventHistory.Entry e)
            => _filter == All || (_filter == Spoken ? e.Spoken : _filter == Silent ? !e.Spoken : e.Category == _filter);

        private void Refresh()
        {
            EventHistory.ReadAll();
            if (_version == EventHistory.Version) return;
            _version = EventHistory.Version;

            var entries = EventHistory.Entries;
            var present = new HashSet<string>();
            foreach (var e in entries) if (e.Category != null) present.Add(e.Category);
            _filters.Clear();
            _filters.Add(All); _filters.Add(Spoken); _filters.Add(Silent);
            foreach (var c in EventTypes.Categories) if (present.Contains(c.Id) || c.Id == _filter) _filters.Add(c.Id);

            _shown.Clear();
            _more = false;
            for (int i = entries.Count - 1; i >= 0; i--)
            {
                if (!Passes(entries[i])) continue;
                if (_shown.Count >= _most) { _more = true; break; }
                _shown.Add(entries[i]);
            }
        }

        private void Pick(string filter) { _filter = filter; _most = Page; _version = -1; }

        public override void Build(GraphBuilder b)
        {
            Refresh();

            b.BeginStop("events").PushContext(FilterLabel(_filter), role: null, positions: false);
            foreach (var e in _shown) Emit(b, e.Node, "history:" + e.Id);
            if (_shown.Count == 0)
                b.AddItem(ControlId.Structural("history:empty"), GraphNodes.Text(() => Loc.T("history.empty")));
            if (_more)
                b.AddItem(ControlId.Structural("history:older"),
                    GraphNodes.Button(() => Loc.T("history.older"), () => { _most += Page; _version = -1; }));
            b.PopContext();

            b.BeginStop("filters").PushContext(Loc.T("history.show"), "list");
            foreach (var f in _filters)
            {
                string filter = f;
                b.AddItem(ControlId.Structural("history:filter:" + filter),
                    GraphNodes.Tab(() => FilterLabel(filter), () => _filter == filter, () => Pick(filter)));
            }
            b.PopContext();
        }

        private sealed class Control { public ControlId Id; public NodeVtable Vtable; }

        private static void Emit(GraphBuilder b, HistoryNode node, string key)
        {
            var c = node.Control as Control;
            if (c == null) node.Control = c = new Control { Id = ControlId.Structural(key), Vtable = Vtable(node) };
            if (node.Children.Count == 0) { b.AddItem(c.Id, c.Vtable); return; }
            b.BeginGroup(c.Id, c.Vtable);
            if (b.IsExpanded(c.Id))
                for (int i = 0; i < node.Children.Count; i++) Emit(b, node.Children[i], key + "/" + i);
            b.EndGroup();
        }

        private static NodeVtable Vtable(HistoryNode node) => new NodeVtable
        {
            ControlType = ControlTypes.Text,
            Announcements = new[] { GraphNodes.LabelPart(() => node.Text) },
            SearchText = () => node.Text,
            OnTooltip = node.Tooltip == null ? (Action)null : () =>
            {
                try { var t = node.Tooltip?.Invoke(); if (t != null) TooltipScreen.Open(t); }
                catch (Exception ex) { Main.Log?.Warning("[events] history tooltip: " + ex.Message); }
            },
        };
    }
}
