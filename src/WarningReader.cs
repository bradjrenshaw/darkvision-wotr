using Kingmaker.Blueprints.Root; // LocalizedTexts
using Kingmaker.PubSubSystem; // EventBus, IWarningNotificationUIHandler
using Kingmaker.UI; // WarningNotificationType

namespace WrathAccess
{
    /// <summary>
    /// Speaks the game's own "you can't do that" warnings (<see cref="IWarningNotificationUIHandler"/>) — the
    /// toast it shows when an action is refused: ability-cast refusals (with the exact restriction reason),
    /// "not enough actions", "no path", save/rest warnings, etc. So a refused cast reports the game's precise
    /// reason instead of a generic guess. A persistent EventBus subscriber; each warning is raised as a
    /// <see cref="WrathAccess.Events.WarningEvent"/>.
    /// </summary>
    internal sealed class WarningReader : IWarningNotificationUIHandler
    {
        private static WarningReader _instance;

        /// <summary>Bumped each time the game raises a warning — callers snapshot it before an action and
        /// compare after to tell whether the game already explained a refusal (so they can supply a generic
        /// fallback only when it stayed silent).</summary>
        public static int Count { get; private set; }

        public static void Initialize()
        {
            if (_instance != null) return;
            _instance = new WarningReader();
            EventBus.Subscribe(_instance);
        }

        /// <summary>Unhook from the game (module hot-reload teardown).</summary>
        public static void Shutdown()
        {
            if (_instance == null) return;
            EventBus.Unsubscribe(_instance);
            _instance = null;
        }

        // Enum form: resolve to the game's localized text (same source the on-screen warnings use).
        public void HandleWarning(WarningNotificationType warningType, bool addToLog = true)
        {
            Count++;
            Speak(LocalizedTexts.Instance?.WarningNotification?.GetText(warningType));
        }

        // Text form: already the reason text (e.g. an ability target restriction's message).
        public void HandleWarning(string text, bool addToLog = true)
        {
            // "Round 2" comes this way too; it refuses nothing, and has an event of its own.
            if (WrathAccess.Events.CombatFlow.IsRoundNotice(text)) return;
            Count++;
            Speak(text);
        }

        // A warning is an EVENT (urgent by default: feedback to something the player just did), so
        // it is configured, prioritized and recorded like everything else.
        private static string _last;
        private static int _lastFrame;

        private static void Speak(string text)
        {
            if (!Main.Enabled || string.IsNullOrWhiteSpace(text)) return;
            text = TextUtil.StripRichText(text);
            if (string.IsNullOrWhiteSpace(text)) return;
            // More than one of the game's windows can raise the same notice at once.
            if (text == _last && UnityEngine.Time.frameCount == _lastFrame) return;
            _last = text;
            _lastFrame = UnityEngine.Time.frameCount;
            WrathAccess.Events.EventDispatcher.Raise(new WrathAccess.Events.WarningEvent(text));
        }
    }
}
