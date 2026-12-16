using System;
using System.Collections.Generic;
using Loadstar;
using Loadstar.Speech;
using WrathAccess.Settings;

namespace WrathAccess.Speech
{
    /// <summary>
    /// Owns the Loadstar speech context (<c>loadstar.dll</c> beside Wrath.exe, with <c>prism.dll</c> for
    /// the screen readers) and the mod's queues: the UI queue (0, sequential — announcements, menus,
    /// dialogue; never interrupts by default) and the EVENTS queue (unlimited overlap — combat bursts).
    /// The DEFAULT config is the root Speech settings and drives all UI speech; the events system speaks
    /// specific things through additional <see cref="SpeechConfig"/>s. Every utterance is a flat profile
    /// handed to the library, which resolves it against its voice tree off the game thread — nothing
    /// here blocks, renders, or touches COM. <see cref="Tts"/> is the call-site facade.
    /// </summary>
    public static class SpeechManager
    {
        private static bool _initialized;
        private static StringSetting _voiceSetting; // the DEFAULT config's voice pick
        private static List<SpeechCategory> _tree;
        private static ulong _treeGeneration;

        /// <summary>The live library context; null until <see cref="EnsureContext"/> opened it (or if
        /// loadstar.dll is missing — then the mod is mute and says so in the log).</summary>
        public static SpeechContext Context { get; private set; }

        /// <summary>The sequential queue every announcement goes through (queue 0 always exists).</summary>
        public const uint UiQueue = 0;

        /// <summary>The unlimited-overlap queue the events system speaks through.</summary>
        public static uint EventQueue { get; private set; }

        /// <summary>The default speech config — the root Speech settings; everything speaks through it.</summary>
        public static SpeechConfig Default { get; private set; }

        /// <summary>Open the library context once (settings-build time, so the voice tree can be shown).
        /// Waits briefly for the first probe — tens of milliseconds; the library never blocks after that.</summary>
        public static void EnsureContext()
        {
            if (Context != null) return;
            try
            {
                var ctx = SpeechContext.Open(); // prism.dll next to Wrath.exe is found by the loader's default search
                var t0 = DateTime.UtcNow;
                while (ctx.Generation == 0 && (DateTime.UtcNow - t0).TotalMilliseconds < 2000)
                    System.Threading.Thread.Sleep(2);
                EventQueue = ctx.CreateQueue(QueueOptions.Unlimited);
                Context = ctx;
                _tree = null;
                Main.Log?.Log("[speech] loadstar speech open in " + (DateTime.UtcNow - t0).TotalMilliseconds.ToString("F0") + " ms; prism: "
                    + (string.IsNullOrEmpty(ctx.PrismVersion) ? "not loaded" : ctx.PrismVersion));
            }
            catch (DllNotFoundException e) { Main.Log?.Error("[speech] loadstar.dll could not be loaded from next to Wrath.exe (missing, or a library it needs is missing) — no speech. " + e.Message); }
            catch (EntryPointNotFoundException e) { Main.Log?.Error("[speech] loadstar.dll is too old (missing lv_* exports) — no speech. " + e.Message); }
            catch (Exception e) { Main.Log?.Error("[speech] speech context failed to open — no speech. " + e); }
        }

        /// <summary>The voice tree snapshot (categories in rank order with their voices), re-read when
        /// the library publishes a new generation.</summary>
        public static IReadOnlyList<SpeechCategory> Tree()
        {
            if (Context == null) return Array.Empty<SpeechCategory>();
            ulong g = Context.Generation;
            if (_tree == null || g != _treeGeneration)
            {
                _tree = Context.GetTree();
                _treeGeneration = g;
            }
            return _tree;
        }

        /// <summary>Build the DEFAULT config into the Speech category (voice pick + synthesizer params),
        /// and adopt it as <see cref="Default"/>.</summary>
        public static void RegisterSettings(CategorySetting speechCategory)
        {
            EnsureContext();
            BuildConfigSchema(speechCategory);
            _voiceSetting = speechCategory.Get<StringSetting>("voice");
            if (_voiceSetting != null) _voiceSetting.Changed += OnDefaultVoiceChanged;
            Default = new SpeechConfig(speechCategory);
        }

        /// <summary>One speech config's schema: the hidden voice pick + the voice settings (rate, pitch,
        /// volume — each shown only when the resolved voice supports it). An additional config
        /// (<paramref name="inheritFrom"/> = the default's tree) inherits the default's values until
        /// overridden, and adds the positional boost (only event speech is ever positioned).</summary>
        public static void BuildConfigSchema(CategorySetting into, CategorySetting inheritFrom = null)
        {
            into.Add(new StringSetting("voice", "Voice", "", "speech.voice") { Hidden = true });
            var prm = new CategorySetting("params", "Voice settings", localizationKey: "speech.params");
            if (inheritFrom == null) BuildParams(prm);
            else
            {
                BuildInheritParams(prm, inheritFrom.Get<CategorySetting>("params"));
                // Playback gain for POSITIONAL speech mixed through the mod's audio, where a synthesizer
                // at full volume is still quiet after distance attenuation. 100 = as rendered.
                prm.Add(new IntSetting("boost", "Positional volume boost", 100, 100, 400, 10, "speech.params.boost"));
            }
            into.Add(prm);
        }

        // Loadstar's own scale: 0..100 maps to the library's 0..1, 50 = the voice's default rate/pitch.
        private static void BuildParams(CategorySetting into)
        {
            into.Add(new IntSetting("rate", "Rate", 60, 0, 100, 5, "speech.params.rate"));
            into.Add(new IntSetting("pitch", "Pitch", 50, 0, 100, 5, "speech.params.pitch"));
            into.Add(new IntSetting("volume", "Volume", 100, 0, 100, 5, "speech.params.volume"));
        }

        // Inherit-aware mirror of the voice settings: each int becomes a NullableIntSetting that
        // follows the default config's same int.
        private static void BuildInheritParams(CategorySetting into, CategorySetting defaultSub)
        {
            var scratch = new CategorySetting("params", "Voice settings");
            BuildParams(scratch);
            foreach (var child in scratch.Children)
                if (child is IntSetting i)
                    into.Add(new NullableIntSetting(i.Key, i.Label, defaultSub?.Get<IntSetting>(i.Key), i.Min, i.Max, i.Step, i.LocalizationKey));
        }

        /// <summary>Arm speech after settings load (the persisted pick applies from the first word).</summary>
        public static void Initialize()
        {
            _initialized = true;
            if (Context != null && Default != null)
            {
                var st = Context.Resolve(Default.Profile, SpeechFeature.Speak, out var voice, out var fellBack, out _);
                Main.Log?.Log("[speech] default voice pick '" + Default.VoiceId + "' -> " + voice.ToString("x")
                    + " (" + (Context.GetVoice(voice)?.Name ?? "?") + ")" + (fellBack ? " [fell back]" : "") + " " + st);
            }
        }

        public static bool Ready => _initialized && Default != null && Context != null;

        /// <summary>Close the library context (module hot-reload teardown): joins its worker, releases
        /// every voice. The next generation re-opens from the persisted settings.</summary>
        public static void Shutdown()
        {
            _initialized = false;
            try { Context?.Dispose(); } catch (Exception e) { Main.Log?.Error("[speech] dispose: " + e.Message); }
            Context = null;
            _tree = null;
        }

        // ---- the default-config speak API (UI / announcements / dialogue) ----

        public static void Speak(string text, bool interrupt = false) { Tap(text); if (Ready) Default.Speak(text, interrupt); }
        public static void Output(string text, bool interrupt = false) { Tap(text); if (Ready) Default.Output(text, interrupt); }

#if DEBUG
        /// <summary>Dev-only tap: every string spoken through the default path is mirrored here so the dev
        /// server's /speech log can read back what was said. Null in a normal run; set by the dev server.</summary>
        public static Action<string> Observer;
        internal static void Tap(string text) { if (!string.IsNullOrEmpty(text)) Observer?.Invoke(text); }
#else
        internal static void Tap(string text) { } // no-op; the dev speech tap exists only in Debug builds
#endif
        public static void Silence() { if (Ready) Default.Silence(); }

        // ---- the events path ----

        /// <summary>Speak an event line through <paramref name="config"/> on the EVENTS queue: synthesizer
        /// voices overlap (combat bursts), a screen reader queues as it always does.</summary>
        /// <param name="front">An urgent line: ahead of anything waiting on the queue, cutting nothing.</param>
        public static bool SpeakEvent(SpeechConfig config, string text, bool front = false)
        {
            if (!Ready || config == null) return false;
            return Context.Output(EventQueue, config.Profile, text, front ? SpeakFlags.Front : SpeakFlags.None, out _) == Status.Ok;
        }

        /// <summary>Speak an event line AT a world position through <paramref name="config"/>: rendered
        /// off-thread by the library and fired into the mod's audio space. A voice that cannot render
        /// (a screen reader) speaks the line flat instead — the user's voice never changes behind their
        /// back. False when there is no Loadstar audio device to fire into (caller speaks flat).</summary>
        public static bool SpeakEventAt(SpeechConfig config, string text, UnityEngine.Vector3 worldPos)
        {
            if (!Ready || config == null) return false;
            var engine = WrathAccess.Audio.LoadstarEngine.Current;
            if (engine == null) return false;
            return engine.TrySpeakAt(Context, EventQueue, config.Profile, text, worldPos, config.Boost);
        }

        private static void OnDefaultVoiceChanged(string voiceId)
        {
            if (!_initialized || !Ready) return; // pre-init writes are just the settings file loading
            var name = Default.ResolvedVoiceName;
            if (string.IsNullOrEmpty(name)) name = Default.VoiceLabel;
            var line = Message.Localized("ui", "speech.voice_changed", new { voice = name }).Resolve();
            Tap(line);
            Default.Output(line);
        }

        /// <summary>Panic recovery (bound to a global hotkey): force the default config back to Automatic
        /// (your screen reader, best available) and ask the library to re-probe, so a reader started
        /// after boot — or a stuck pick — can't keep us silent. Safe to call any time.</summary>
        public static void ResetToPrism()
        {
            if (!Ready) return;
            Context.Refresh();
            var voice = Default.Tree?.Get<StringSetting>("voice");
            bool willAnnounceViaChange = voice != null && !SpeechVoices.IsInherit(voice.Get()) && voice.Get() != SpeechVoices.Auto;
            voice?.Set(SpeechVoices.Auto); // persist; fires OnDefaultVoiceChanged IF it changed
            if (!willAnnounceViaChange)
            {
                var name = Default.ResolvedVoiceName;
                Default.Output(Message.Localized("ui", "speech.reset_prism", new { handler = string.IsNullOrEmpty(name) ? "none" : name }).Resolve(), interrupt: true);
            }
            Main.Log?.Log("[speech] reset-to-automatic-voice requested.");
        }
    }
}
