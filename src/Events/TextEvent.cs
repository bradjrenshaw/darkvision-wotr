namespace WrathAccess.Events
{
    /// <summary>A line of the game's own text, spoken as the game wrote it: one message from one of
    /// the game's log threads. Every log thread is an event type (see <see cref="EventTypes"/>); a
    /// family that later gets structured events retires its text type in the same change.</summary>
    internal sealed class TextEvent : ModEvent
    {
        private readonly EventType _type;
        private readonly string _text;
        private readonly bool _voiced;

        public TextEvent(EventType type, string text, bool voiced = false)
        {
            _type = type;
            _text = text;
            _voiced = voiced;
        }

        public override EventType Type => _type;
        public override bool Voiced => _voiced;
        public override Message GetMessage() => Message.Raw(_text);
    }

    /// <summary>One of the game's "you can't do that" warnings (the toast shown when an action is
    /// refused), raised by <see cref="WrathAccess.WarningReader"/> the moment the game raises it.
    /// Urgent by default: it is feedback to something the player just did.</summary>
    [EventSettings("Warnings", "feedback", Text = true)]
    internal sealed class WarningEvent : ModEvent
    {
        private readonly string _text;
        public WarningEvent(string text) { _text = text; }
        public override Message GetMessage() => Message.Raw(_text);
    }
}
