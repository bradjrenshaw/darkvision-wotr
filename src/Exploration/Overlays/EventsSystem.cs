using System.Collections.Generic;
using WrathAccess.Events;
using WrathAccess.Settings;

namespace WrathAccess.Exploration.Overlays
{
    /// <summary>
    /// Events as an overlay system (docs/design/events-system.md, 4.7): an overlay is a settings
    /// profile, and how events are read is part of it. This system HOLDS SETTINGS ONLY: the shared
    /// defaults (the Events tab), each overlay's on/off mode, and an overlay's own copy of the whole
    /// events tree once it chooses to customize. It does no per-frame work; the pipeline
    /// (<see cref="EventDispatcher"/>) runs whether or not an overlay is live and asks
    /// <see cref="Current"/> which settings apply. With overlays cycled off, the invisible Default
    /// overlay's settings apply, so events read the same either way.
    /// </summary>
    internal sealed class EventsSystem : OverlaySystem
    {
        public override string Name => "Events";
        public override string Key => "events";
        public override OverlayScope Scope => OverlayScope.Both;

        // Not tied to the cursor: "when moving" has no meaning here.
        public override IReadOnlyList<OverlayMode> SupportedModes => OverlayModes.OffContinuous;

        public override void RegisterSettings(CategorySetting cat) => EventSettings.Build(cat);

        /// <summary>The events tree this overlay reads: its own copy when customized, else the shared defaults.</summary>
        public CategorySetting Tree => Settings;

        public bool On => Mode != OverlayMode.Off;

        /// <summary>The events settings in force: the selected overlay's, or the Default overlay's
        /// when overlays are off. Null only before the overlays have been built.</summary>
        public static EventsSystem Current
            => (OverlayManager.Selected ?? OverlaySettingsRegistry.DefaultOverlay)?.Get<EventsSystem>();
    }
}
