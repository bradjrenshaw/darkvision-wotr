using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Kingmaker;
using Kingmaker.GameModes; // GameModeType
using Kingmaker.Modding; // OwlcatModification (the game's native mod system)
using Kingmaker.PubSubSystem; // EventBus, INewServiceWindowUIHandler (service-window hotkeys)
using Kingmaker.UI.MVVM._VM.ServiceWindows; // ServiceWindowsType
using UnityEngine;
using WrathAccess.Audio;
using WrathAccess.Exploration.Overlays;
using WrathAccess.Input;
using WrathAccess.Screens;
using WrathAccess.UI; // NavDirection
using WrathAccess.UI.Graph;

namespace WrathAccess
{
    /// <summary>
    /// The reloadable feature MODULE — everything the mod does, minus what can never reload (the
    /// host: entry point, Ticker, dev-server socket, module loader — see <c>src/Host/Main.cs</c>).
    /// The host byte-loads this assembly (Module/WrathAccess.Module.dll) and drives it through
    /// <see cref="Modularity.IModModule"/>: <see cref="Load"/> once (the boot sequence that used to
    /// be the entry point), <see cref="Tick"/> per frame, and <see cref="Dispose"/> to undo every
    /// persistent game-side hook so a fresh generation can hot-swap in without a restart.
    /// Host services are plain statics on <c>Main</c> (Log/ModDir/Enabled) — the module references
    /// the host assembly directly.
    /// </summary>
    public sealed class ModuleMain : WrathAccess.Modularity.IModModule
    {
        private static ModLogger Log => Main.Log;
        private static bool Enabled => Main.Enabled;

        private static Harmony _harmony;
        private static GameObject _go; // module-owned components (ListenerAnchor); destroyed on Dispose

        public void Load()
        {
            try
            {
                // Statics survive a hot reload of an UNCHANGED dll (Mono binds by name and hands back the
                // same image), so Dispose's focus-off would otherwise stick: the reloaded module came up
                // deaf to every key. Re-arm the boot-time engage explicitly.
                _bootFocusPending = true;
                WrathAccess.Localization.LocalizationManager.Initialize(); // wire Message's resolver early
                // Per-GENERATION Harmony id: Dispose unpatches by id, and a fixed id would strip a
                // newer generation's patches if an old Dispose ever ran late.
                _harmony = new Harmony("WrathAccess.gen" + WrathAccess.Modularity.ModuleLoader.Generation);
                _harmony.PatchAll(Assembly.GetExecutingAssembly());
                // Verify the pointer-cursor patch actually attached (this class of bug has bitten us before).
                var tick = HarmonyLib.AccessTools.Method(typeof(Kingmaker.Controllers.Clicks.PointerController), "Tick");
                var pinfo = tick != null ? Harmony.GetPatchInfo(tick) : null;
                Log.Log("[patch] PointerController.Tick found=" + (tick != null)
                    + " postfixes=" + (pinfo?.Postfixes?.Count ?? 0));
                RegisterInput();
                // Mod settings tree (the mod menu's tabs are its top-level categories). Built before load
                // so saved config (settings.json under the persistent data dir) overrides the defaults.
                BuildSettings();
                WrathAccess.Settings.ModSettings.Initialize(
                    System.IO.Path.Combine(UnityEngine.Application.persistentDataPath, "WrathAccess"));
                // Speech comes up AFTER settings load so the persisted handler/backend choices apply.
                WrathAccess.Speech.SpeechManager.Initialize();
                // Overlays are built AFTER load: the saved overlay-id list (incl. user-added ones) is only
                // known once settings have loaded, then their saved values are re-applied to the new subtrees.
                WrathAccess.Exploration.Overlays.OverlaySettingsRegistry.BuildOverlays();
                // Build the saved additional speech configs + re-apply their values (same post-load pattern).
                WrathAccess.Speech.SpeechConfigRegistry.BuildConfigs();
                // Event settings (built after the config roster so the speech-config pickers list them).
                WrathAccess.Events.EventRegistry.RegisterDefaults();
                ScreenManager.Initialize();
                // Game-log reading (barks, rolls, loot, …) lives in the overlays' Log system — see
                // Overlays.LogSystem (per-overlay, per-message-type toggles) fed by the LogFeed Harmony tap.
                WarningReader.Initialize(); // speak the game's "can't do that" warnings (refusal reasons)
                WrathAccess.Exploration.CombineMenu.Initialize(); // the game's combine radial (puzzle slab spaces) as a menu
                WrathAccess.ModUI.ModUi.Initialize(); // other mods' windows (Unity Mod Manager etc.); hooks nothing until one opens
                WrathAccess.ModUI.Reflect.Reset();          // late-bound members of other mods: look them up afresh
                WrathAccess.ModUI.Mods.Bi2tl.Bi2tl.Reset(); // Buff It 2 The Limit (found by name when it is installed)
                WrathAccess.Events.EventBusAdapter.Initialize(); // turn game damage/buff events into mod events
                DialogVisibility.Initialize(); // track when the dialogue window is actually shown/clickable
                // Per-area curated data (assets/descriptions) re-reads on the next tick. A hot reload of an
                // UNCHANGED module dll re-runs Load on the same image (Mono binds by name), so the
                // area-keyed caches would otherwise survive it and hide freshly deployed prose.
                WrathAccess.Exploration.EnvDescriptions.Refresh(null);
                WrathAccess.Exploration.AreaDetails.Refresh(null);
                WrathAccess.Exploration.Composites.Refresh(null);
                WrathAccess.Exploration.ObjectNames.Refresh(null);

                // Module-owned components on a module-owned GameObject (destroyed on Dispose).
                // The virtual audio head (+10000: its LateUpdate must land AFTER the game's camera
                // snap so the listener override wins while active). The per-frame Ticker lives in
                // the HOST — it drives this module's Tick through the loader.
                _go = new GameObject("WrathAccess.Module");
                UnityEngine.Object.DontDestroyOnLoad(_go);
                _go.AddComponent<WrathAccess.Exploration.ListenerAnchor>();
                _go.AddComponent<WrathAccess.Exploration.CameraFollowCursor>();

#if DEBUG
                // Module-owned dev routes on the host's dev server (inert unless the server started).
                WrathAccess.Dev.DevModuleRoutes.Register();
#endif

                Log.Log("WrathAccess module initialized. " + BuildStamp());
                Tts.Speak(Loc.T("app.loaded"));
            }
            catch (Exception e)
            {
                Log.Error("Module initialization failed: " + e);
            }
        }

        /// <summary>Undo every persistent game-side hook Load created (see IModModule docs). Runs
        /// BEFORE the next generation loads — our systems are process-global, and two live
        /// generations would double-subscribe and double-speak.</summary>
        public void Dispose()
        {
            try { KingdomBuildingCatalogScreen.CloseActive(); } catch (Exception e) { Log?.Error("[dispose] building catalog: " + e); }
            try { FocusMode.Set(false); } catch (Exception e) { Log?.Error("[dispose] focus: " + e); } // releases the KeyboardAccess scope
            try { OverlayManager.DisengageForReload(); } catch (Exception e) { Log?.Error("[dispose] overlays: " + e); } // overlay systems release their NAudio voices
            try { WrathAccess.Audio.AudioEngines.ShutdownAll(); } catch (Exception e) { Log?.Error("[dispose] audio: " + e); }
            try { WrathAccess.Audio.WwiseRuntimeConfig.ReleaseFrameCap(); } catch (Exception e) { Log?.Error("[dispose] frame cap: " + e); }
            try { WrathAccess.Speech.SpeechManager.Shutdown(); } catch (Exception e) { Log?.Error("[dispose] speech: " + e); }
            try { WarningReader.Shutdown(); } catch (Exception e) { Log?.Error("[dispose] warnings: " + e); }
            try { WrathAccess.Exploration.CombineMenu.Shutdown(); } catch (Exception e) { Log?.Error("[dispose] combine: " + e); }
            try { WrathAccess.ModUI.ModUi.Shutdown(); } catch (Exception e) { Log?.Error("[dispose] modui: " + e); }
            try { WrathAccess.Events.EventBusAdapter.Shutdown(); } catch (Exception e) { Log?.Error("[dispose] events: " + e); }
            try { DialogVisibility.Shutdown(); } catch (Exception e) { Log?.Error("[dispose] dialog: " + e); }
            try { _harmony?.UnpatchAll(_harmony.Id); } catch (Exception e) { Log?.Error("[dispose] harmony: " + e); }
            _harmony = null;
#if DEBUG
            try { WrathAccess.Dev.DevModuleRoutes.Unregister(); } catch (Exception e) { Log?.Error("[dispose] dev routes: " + e); }
#endif
            try { if (_go != null) UnityEngine.Object.Destroy(_go); } catch (Exception e) { Log?.Error("[dispose] gameobject: " + e); }
            _go = null;
        }

        // The loaded DLL's build time + path, logged at startup so we can confirm from Player.log which
        // build is actually running (the game loads the assembly at boot — code changes need a restart).
        private static string BuildStamp()
        {
            try
            {
                var path = Assembly.GetExecutingAssembly().Location;
                return "Build " + System.IO.File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm:ss") + " (" + path + ")";
            }
            catch { return "Build ?"; }
        }

        // Focus mode starts ON (no hotkey ritual every launch) — but the game's Keyboard doesn't exist
        // yet at our entry point (GameStarter), so engage on the first frame it does. One-shot: a later
        // manual toggle-off stays off.
        private static bool _bootFocusPending = true;

        // Auto-open the setup wizard once when we first reach the main menu, but only until the user has
        // been through it once (gated on the persisted wizard.completed flag). Per-launch one-shot.
        private static bool _setupWizardPending = true;

        private static bool WizardAlreadyShown()
            => WrathAccess.Settings.ModSettings.GetSetting<WrathAccess.Settings.BoolSetting>("wizard.completed")?.Get() ?? false;

        // React to the game's Modifications-window disable (host flips Main.Enabled): drop focus mode
        // once so the game's own keyboard comes back, then idle.
        private static bool _wasEnabled = true;

        public void Tick()
        {
            if (!Enabled)
            {
                if (_wasEnabled)
                {
                    _wasEnabled = false;
                    WarningReader.ClearPending();
                    try { KingdomBuildingCatalogScreen.CloseActive(); } catch (Exception e) { Log?.Error("[disable] building catalog: " + e); }
                    try { FocusMode.Set(false); WrathAccess.Audio.WwiseRuntimeConfig.ReleaseFrameCap(); } catch { }
                }
                return;
            }
            _wasEnabled = true;
            if (_bootFocusPending && Game.Instance?.Keyboard != null)
            {
                _bootFocusPending = false;
                FocusMode.Set(true); // silent: the first screen announcement signals we're live
            }
            WrathAccess.Localization.LocalizationManager.Tick(); // pick up a live game-language swap
            WrathAccess.Audio.AudioEngines.Tick(); // keep the mod's output on a live device (headset re-plug)
            FocusMode.Tick(); // re-acquire the hotkey-suppression scope if the game rebuilt its keyboard
            WrathAccess.Audio.WwiseRuntimeConfig.Tick(); // apply panning rule + background-audio options (game audio)
            InputManager.Tick();
            // First-run experience: the instant we reach the main menu (after the boot "loaded" readout),
            // open the setup wizard — but only until it's been shown once (wizard.completed, set on dismissal).
            // Done BEFORE ScreenManager.Tick so the wizard lands on top in the SAME frame and the menu (and its
            // Continue button) is never read out first; gated on the game's IsMainMenu rather than our menu
            // screen being Current (which would already have announced).
            if (_setupWizardPending && !WizardAlreadyShown() && (Game.Instance?.RootUiContext?.IsMainMenu ?? false))
            {
                _setupWizardPending = false;
                WrathAccess.Screens.SetupWizardScreen.Open();
            }
            WrathAccess.ModUI.ModUi.Tick(); // is another mod's window open? (before the stack resolves, so its screen lands this frame)
            ScreenManager.Tick();
            WarningReader.Tick();
            KingdomWorldMap.Tick();
            WrathAccess.UI.Navigation.TickTypeahead(); // typed letters → type-ahead search (after dispatch)
            ControlState.Tick(); // settle the debounced control state before its consumers below
            TickPause(); // announce the game's pause state whenever it changes (ours OR the game's own)
            TickControl(); // chime when a cutscene/scripted event takes or returns control of the party
            WrathAccess.Exploration.CombatMode.TickTurn(); // announce whose turn it is in turn-based combat
            WrathAccess.Exploration.WorldModel.Tick(); // refresh the area entity registry before consumers read it
            WrathAccess.Exploration.FogExplored.Tick(UnityEngine.Time.unscaledDeltaTime); // read the game's explored layer (fog G channel)
            WrathAccess.Exploration.RoomMap.Tick(); // (re)build the room segmentation on area-part change
            WrathAccess.Exploration.Targeting.Tick(); // per-frame upkeep for targeting modes (e.g. finish a pending rest)
            // Unscaled delta: the cursor is a real-time UI element — it must keep moving while the game is
            // paused (the game-scaled dt is 0 when paused, which froze continuous-mode movement).
            // Ticks the active overlay: movement modes (glide) update the cursor, then systems (sonar,
            // wall tones, fog/object cues) read the fresh position.
            WrathAccess.Exploration.ListenerFrame.Tick(UnityEngine.Time.unscaledDeltaTime); // continuous Q/E turning, before the systems that read Facing
            OverlayManager.Tick(UnityEngine.Time.unscaledDeltaTime); // the live context's cursor (in-area / world map), then the engaged overlay's systems
            WrathAccess.Audio.SpatialSources.Tick(); // re-spatialise live one-shots against the cursors just moved above
            WrathAccess.Events.EventBusAdapter.Tick(); // reconcile this frame's buff churn into gain/loss events
            WrathAccess.Events.EventDispatcher.Tick(); // flush this frame's queued events (damage, buffs, room changes)
        }

        // Space's exploration job: toggle the game's pause. Only when focus mode owns the keyboard AND
        // we're in plain exploration — focus off lets the game's own Space pause, and on a UI screen the
        // navigator consumed Space for the tooltip (so this never fires there). Uses the game's own
        // PauseBind so combat/global-map are handled exactly as the native binding does.
        private static void TogglePauseIfExploring()
        {
            if (!FocusMode.Active) return;
            var current = ScreenManager.Current;
            if (current == null || current.Key != "ctx.ingame") return;
            if (WrathAccess.UI.Navigation.HasFocus) return; // focused in the HUD → Space is a UI key, not pause
            // Just toggle; TickPause announces the resulting state change (PauseBind is async, and the game
            // also pauses on its own — e.g. combat start — so we react to the state, not this keypress).
            Game.Instance?.PauseBind();
        }

        // Announce pause/unpause whenever the game's real pause state flips during gameplay — catching the
        // game's own auto-pauses (e.g. combat start), not just our Space toggle. Gated on the active screen
        // being a play context, so menus/dialogue that auto-pause don't redundantly say "Paused" (they
        // announce themselves). Nullable baseline: don't fire on the first sample, and reset out of play so
        // re-entry is silent.
        private static bool? _wasPaused;
        private static void TickPause()
        {
            var game = Game.Instance;
            var key = ScreenManager.Current?.Key;
            bool inPlay = game != null
                && (key == "ctx.ingame" || key == "ctx.tacticalcombat" || key == "ctx.globalmap");
            if (!inPlay) { _wasPaused = null; return; }
            bool paused = game.IsPaused;
            if (_wasPaused.HasValue && paused != _wasPaused.Value)
                Tts.Speak(Loc.T(paused ? "pause.paused" : "pause.unpaused"));
            _wasPaused = paused;
        }

        // Chime when control of the party is lost to / regained from a cutscene or scripted event —
        // reacting to ControlState.Settled (the debounced cutscene/dialogue state — the player's own
        // windows and the escape menu never chime). Gated to being in a local area (menus never chime). Nullable
        // baseline SEEDED FROM THE RAW state on (re-)entry: across an area load the settled value can
        // still be catching up to the already-true raw one, and a settled-value baseline would chime a
        // phantom "gained" on every load. Entering mid-intro-cutscene thus baselines to no-control
        // silently and chimes "gained" only when the cutscene ends.
        private static bool? _hadControl; // last CHIMED state; null = re-baseline on next in-game frame
        private static void TickControl()
        {
            var game = Game.Instance;
            if (game == null || game.RootUiContext == null || !game.RootUiContext.IsInGame) { _hadControl = null; return; }
            if (!_hadControl.HasValue) { _hadControl = !ControlState.Scripted; return; }
            bool settled = ControlState.Settled;
            if (settled == _hadControl.Value) return;
            WrathAccess.Audio.AudioEngines.Current.Play2D(System.IO.Path.Combine(OverlayAudio.Dir,
                settled ? "control_gained.wav" : "control_lost.wav"), OverlayAudio.Cue);
            _hadControl = settled;
        }

        // Game modes where a quick-save is sensible — normal play, paused, world/global map, kingdom, and
        // service/fullscreen windows. Not dialogue, cutscenes, rest, turn-based combat, loading, etc. This
        // approximates the game's own save-allowed set without reproducing its keybinding registration.
        private static readonly HashSet<GameModeType> QuickSaveModes = new HashSet<GameModeType>
        {
            GameModeType.Default, GameModeType.Pause, GameModeType.GlobalMap,
            GameModeType.Kingdom, GameModeType.KingdomSettlement, GameModeType.FullScreenUi,
        };

        // F5 quick-save. Only while focus mode owns the keyboard: F5 is the game's own quick-save key, but
        // focus mode suppresses the game's keyboard, so we stand in for it here; with focus off the game's
        // native F5 saves and ours must not fire (no double-save). Calls the game's own MakeQuickSave.
        private static void QuickSave()
        {
            if (!FocusMode.Active) return;
            var game = Game.Instance;
            if (game == null) return;
            if (!QuickSaveModes.Contains(game.CurrentMode)) { Tts.Speak(Loc.T("save.cant")); return; }
            try { game.MakeQuickSave(); Tts.Speak(Loc.T("save.saving")); }
            catch (Exception e) { Log.Error("[quicksave] " + e); Tts.Speak(Loc.T("save.failed")); }
        }

        // F8 quick-load: the game's own QuickLoadGame (newest quick save; it refuses during character
        // creation itself). Focus mode only, like F5. Available in an area, on the world map,
        // in kingdom management or in a crusade battle. Blocked at the main menu or during loading.
        private static void QuickLoad()
        {
            if (!FocusMode.Active) return;
            var game = Game.Instance;
            var rc = game?.RootUiContext;
            if (rc == null || rc.IsMainMenu
                || !(rc.IsInGame || rc.IsGlobalMap || rc.IsTacticalCombat || rc.IsKingdom || rc.IsCityBuilder)) return;
            var lp = Kingmaker.EntitySystem.Persistence.LoadingProcess.Instance;
            if (lp != null && lp.IsLoadingScreenActive) return;
            try
            {
                game.SaveManager.UpdateSaveListIfNeeded();
                if (game.SaveManager.GetNewestQuickslot() == null) { Tts.Speak(Loc.T("load.no_quick_save")); return; }
                Tts.Speak(Loc.T("load.loading"));
                game.QuickLoadGame();
            }
            catch (Exception e) { Log.Error("[quickload] " + e); Tts.Speak(Loc.T("load.failed")); }
        }

        // Open (toggle) a service window the game's own way: the EventBus reaches whichever ServiceWindowsVM
        // is live — the in-area one (InGameVM) or the world-map one (GlobalMapVM) — so one call works in both.
        private static void OpenWindow(ServiceWindowsType type)
            => EventBus.RaiseEvent(delegate(INewServiceWindowUIHandler h) { h.HandleOpenWindowOfType(type); });

        // One physical key, per-screen behaviour: the shared Exploration actions dispatch to whichever
        // context is on top — in-area, the local map screen, or the world map — so the SAME binding set
        // (and the same rebinds) drives all three. A context without a sink simply ignores the key.
        // (Sinks keep their own gates too — Scanner requires ctx.ingame etc. — belt and braces.)
        private static Action Route(Action inArea = null, Action localMap = null, Action worldMap = null, Action tactical = null)
            => () =>
            {
                var key = WrathAccess.Screens.ScreenManager.Current?.Key;
                if (key == "ctx.ingame") inArea?.Invoke();
                else if (key == WrathAccess.Screens.LocalMapScreen.ScreenKey) localMap?.Invoke();
                else if (GlobalMapScreen.OwnsMapInput) worldMap?.Invoke();
                else if (key == WrathAccess.Screens.TacticalCombatScreen.ScreenKey) tactical?.Invoke();
            };

        // Flip the game's real-time-with-pause <-> turn-based combat mode. We only flip the EnableTurnBasedMode
        // setting — the game's GameSettingsController hooks its OnValueChanged and applies every state change
        // (combat mode switch, etc.), so we mirror the game's own toggle exactly rather than driving state.
        private static void ToggleCombatMode()
        {
            var rc = Game.Instance?.RootUiContext;
            if (rc == null || !rc.IsInGame) return; // only in a loaded area (where combat happens)
            var setting = Kingmaker.Settings.SettingsRoot.Game.TurnBased.EnableTurnBasedMode;
            bool nowTurnBased = !setting; // the mode we're switching TO
            // The game's own mode-change cue for the target mode, then flip (it confirms + propagates).
            UiSound.Play(nowTurnBased ? Kingmaker.UI.UISoundType.ChangeModeTBM : Kingmaker.UI.UISoundType.ChangeModeRTWP);
            setting.SetValueAndConfirm(nowTurnBased);
            Tts.Speak(Message.Localized("ui", nowTurnBased ? "combat.mode_turn_based" : "combat.mode_real_time").Resolve());
        }

        /// <summary>
        /// Temporary proof-of-life bindings for the input/speech/suppression slice.
        /// These get replaced by real navigation + a rebindable action set.
        /// </summary>
        // The mod settings tree (its top-level categories become the mod menu's tabs): Input — every
        // input action as a rebindable BindingSetting — and UI — announcement-verbosity toggles the
        // AnnouncementComposer consults live (off → that part is no longer spoken anywhere).
        private static void BuildSettings()
        {
            var bindings = new WrathAccess.Settings.CategorySetting("bindings", "Input", localizationKey: "category.input");
            // DISPLAY tree only — registration categories/groups (the input semantics: claim chain,
            // conflict scope) are untouched. Organized by the user's mental model, five top-level
            // groups, merging the tiny semantic categories (Global + InGame + Windows -> General) and
            // consolidating Exploration's eight registration groups into four; the World map and
            // Formation registration groups are redundant with their display category and flatten away.
            var displayCats = new[]
            {
                ("general", "General", new[] { InputCategory.Global, InputCategory.InGame, InputCategory.Windows }),
                ("ui", "Menus", new[] { InputCategory.UI }),
                ("explore", "Exploration", new[] { InputCategory.Exploration }),
                ("worldmap", "World map", new[] { InputCategory.WorldMap }),
                ("kingdom", "Kingdom management", new[] { InputCategory.Kingdom, InputCategory.SettlementGrid, InputCategory.KingdomMap }),
                ("localmap", "Local map", new[] { InputCategory.LocalMap }),
                ("formation", "Formation editor", new[] { InputCategory.Formation }),
            };
            string DisplayGroup(string g)
            {
                switch (g)
                {
                    case "cursor": case "camera": return "movement";
                    case "scanner": case "review": return "scanreview";
                    case "party": case "combat": return "partycombat";
                    case "overlays": case "buffers": return "audio";
                    case "worldmap": case "formation": case "localmap": return null; // redundant with the category
                    default: return g;
                }
            }
            // Dev tooling — functional but not settings-surface material.
            var debugActions = new System.Collections.Generic.HashSet<string>
                { "speak_test", "scan.debugShowAll", "scan.debugDumpNames", "scan.debugAreaParts" };
            foreach (var (key, label, cats) in displayCats)
            {
                var catGroup = new WrathAccess.Settings.CategorySetting(key, label, localizationKey: "input." + key);
                // Ungrouped actions sit at the category root; grouped ones nest in named sub-trees.
                // Display order: the sub-trees first (alphabetical by localized label), then the root
                // rebind rows (alphabetical too).
                var leaves = new System.Collections.Generic.List<WrathAccess.Settings.BindingSetting>();
                var subGroups = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<WrathAccess.Settings.BindingSetting>>();
                foreach (var a in InputManager.Actions)
                {
                    if (System.Array.IndexOf(cats, a.Category) < 0 || debugActions.Contains(a.Key)) continue;
                    var row = new WrathAccess.Settings.BindingSetting(a);
                    var g = DisplayGroup(a.Group);
                    if (g == null) { leaves.Add(row); continue; }
                    if (!subGroups.TryGetValue(g, out var rows))
                        subGroups[g] = rows = new System.Collections.Generic.List<WrathAccess.Settings.BindingSetting>();
                    rows.Add(row);
                }
                foreach (var g in System.Linq.Enumerable.OrderBy(subGroups.Keys,
                    k => WrathAccess.Localization.LocalizationManager.GetOrDefault("settings", "input.group." + k, k),
                    StringComparer.CurrentCultureIgnoreCase))
                {
                    var sub = new WrathAccess.Settings.CategorySetting(g, g, localizationKey: "input.group." + g);
                    foreach (var b in System.Linq.Enumerable.OrderBy(subGroups[g], r => r.Label, StringComparer.CurrentCultureIgnoreCase))
                        sub.Add(b);
                    catGroup.Add(sub);
                }
                foreach (var b in System.Linq.Enumerable.OrderBy(leaves, r => r.Label, StringComparer.CurrentCultureIgnoreCase))
                    catGroup.Add(b);
                bindings.Add(catGroup);
            }
            WrathAccess.Settings.ModSettings.Root.Add(bindings);

            // UI = per-announcement settings (global toggles) + per-element-type overrides, discovered
            // by reflection. Creates "announcements" + "ui" categories under the settings Root.
            WrathAccess.UI.Announcements.AnnouncementRegistry.RegisterDefaults();
            // The graph announcer consults the same announcement settings (per control type + per kind).
            WrathAccess.UI.Graph.GraphAnnouncer.PartFilter = (type, part) =>
                WrathAccess.UI.Announcements.AnnouncementRegistry.PartEnabled(type?.Key, part.Kind);
            // Group headers speak their expanded/collapsed state (localized; same words the old tree used).
            WrathAccess.UI.Graph.GraphAnnouncer.ExpandedStateText = expanded =>
                Loc.T(expanded ? "role.expanded" : "role.collapsed");
            WrathAccess.UI.Graph.GraphAnnouncer.PositionText = (index, count) =>
                Loc.T("nav.position", new { index, count });

            // Scan-item (proxy) announcements: their own parallel pipeline (NOT UI elements) — global
            // per-part toggles + per-proxy-type overrides. Creates "proxy_announce" + "proxy_elem".
            WrathAccess.Exploration.Announce.ScanAnnounceRegistry.RegisterDefaults();

            // Enhancements = deliberate deviations from sighted parity that materially help blind
            // players — opt-outable, gathered under one category (see Enhancements).
            WrathAccess.Enhancements.RegisterSettings();

            // Vision = low-vision aids (the follow-cursor camera lives here).
            WrathAccess.Exploration.CameraFollowCursor.RegisterSettings();

            // Audio = settings-wide master volume (every overlay sound system scales by it).
            var audio = new WrathAccess.Settings.CategorySetting("audio", "Audio", localizationKey: "category.audio");
            audio.Add(new WrathAccess.Settings.IntSetting("master_volume", "Master volume", 100, 0, 100, 5, "audio.master_volume"));
            WrathAccess.Settings.ModSettings.Root.Add(audio);

            // Internal wizard state (hidden): the ids of the three speech configs the setup wizard created for
            // positional events (a distinct enemy voice + ally voice + sourceless/unitless voice), so a re-run
            // reuses/re-tunes them instead of piling up duplicates.
            var wizard = new WrathAccess.Settings.CategorySetting("wizard", "Wizard", localizationKey: "category.wizard");
            wizard.Add(new WrathAccess.Settings.StringSetting("enemy_config", "Enemy event speech config", "", "wizard.enemy_config") { Hidden = true });
            wizard.Add(new WrathAccess.Settings.StringSetting("ally_config", "Ally event speech config", "", "wizard.ally_config") { Hidden = true });
            wizard.Add(new WrathAccess.Settings.StringSetting("unitless_config", "Sourceless event speech config", "", "wizard.unitless_config") { Hidden = true });
            // First-run flag: set when the user dismisses the wizard; gates the launch auto-open below.
            wizard.Add(new WrathAccess.Settings.BoolSetting("completed", "Setup wizard shown", false, "wizard.completed") { Hidden = true });
            WrathAccess.Settings.ModSettings.Root.Add(wizard);
            // The shared sonar-sound taxonomy (global, like the volumes): per-node sound picks the
            // sonar/object cues resolve live. Shown on the Sonar tab.
            WrathAccess.Exploration.ScanSounds.RegisterSettings();
            // Per-entity-type Listed switches (separate from the sound picks) — gate the scanner
            // lists, Everything, review cycles and the sonar. Shown per node on the Scanner tab.
            WrathAccess.Exploration.ScanEnabled.RegisterSettings();

            // Overlays = the data-driven area-overlay configs (composition per overlay + shared defaults); also
            // builds the live Overlay objects and installs them in OverlayManager.
            WrathAccess.Exploration.Overlays.OverlaySettingsRegistry.Register();

            // Speech tab: the handler dropdown (Prism / SAPI / Clipboard, auto by default) + each
            // handler's own settings subtree, all rendered by the settings treeview.
            var speech = new WrathAccess.Settings.CategorySetting("speech", "Speech", localizationKey: "category.speech");
            WrathAccess.Speech.SpeechManager.RegisterSettings(speech);
            WrathAccess.Settings.ModSettings.Root.Add(speech);
            // The additional-speech-config roster (advanced; the events system speaks through these).
            // Pre-load like overlays: create the id list now so Load restores it; subtrees built after.
            WrathAccess.Speech.SpeechConfigRegistry.Register();
        }

        private static void RegisterInput()
        {
            // ---- Global: always live, even when focus mode is off (handlers self-gate as needed) ----
            InputManager.Register("toggle_focus", "Toggle focus mode", InputCategory.Global, () =>
            {
                FocusMode.Toggle();
                Tts.Speak(Loc.T(FocusMode.Active ? "focus.on" : "focus.off"));
                if (FocusMode.Active) WrathAccess.UI.Navigation.AnnounceCurrent();
            }).AddBinding(KeyCode.A, ctrl: true, shift: true);

            InputManager.Register("speak_test", "Speak test", InputCategory.Global, () =>
                Tts.Speak("Darkvision input and speech are working."))
                .AddBinding(KeyCode.T, ctrl: true, shift: true);

            // Quick save (the game's own MakeQuickSave). Self-gates to focus mode + a save-allowed mode.
            InputManager.Register("game.quickSave", "Quick save", InputCategory.Global, QuickSave)
                .AddBinding(KeyCode.F5);
            // Quick load (the game's own QuickLoadGame), on the game's own F8.
            InputManager.Register("game.quickLoad", "Quick load", InputCategory.Global, QuickLoad)
                .AddBinding(KeyCode.F8);

            // Mod menu - Ctrl+M, available everywhere (fires in either focus mode). The setup wizard is
            // reached from here (and auto-runs on first launch); no dedicated hotkey.
            InputManager.Register("mod.menu", "Open mod menu", InputCategory.Global,
                () => WrathAccess.Screens.ModMenuScreen.Toggle()).AddBinding(KeyCode.M, ctrl: true);

            // Panic recovery: force speech back to Prism (best backend) from ANYWHERE, so a blind player who
            // switched to a broken engine/backend and went silent can always get a voice back without needing
            // to navigate a menu they can't hear.
            InputManager.Register("speech.resetPrism", "Reset speech to Prism", InputCategory.Global,
                () => WrathAccess.Speech.SpeechManager.ResetToPrism()).AddBinding(KeyCode.F9);

            // ---- UI: screen/menu navigation (dispatched into the active navigator) ----
            InputManager.Register("ui.up", "Navigate up", InputCategory.UI).AddBinding(KeyCode.UpArrow).Repeating();
            InputManager.Register("ui.down", "Navigate down", InputCategory.UI).AddBinding(KeyCode.DownArrow).Repeating();
            InputManager.Register("ui.left", "Navigate left", InputCategory.UI).AddBinding(KeyCode.LeftArrow).Repeating();
            InputManager.Register("ui.right", "Navigate right", InputCategory.UI).AddBinding(KeyCode.RightArrow).Repeating();
            InputManager.Register("ui.next", "Next region (Tab)", InputCategory.UI).AddBinding(KeyCode.Tab).Repeating();
            InputManager.Register("ui.prev", "Previous region (Shift+Tab)", InputCategory.UI).AddBinding(KeyCode.Tab, shift: true).Repeating();
            InputManager.Register("ui.activate", "Activate control", InputCategory.UI)
                .AddBinding(KeyCode.Return).AddBinding(KeyCode.KeypadEnter);
            InputManager.Register("ui.secondary", "Secondary action", InputCategory.UI).AddBinding(KeyCode.Backspace);
            InputManager.Register("ui.back", "Back / close", InputCategory.UI).AddBinding(KeyCode.Escape);
            // Space + F1 (one action, two bindings): while a type-ahead search is live, Space extends
            // the search buffer (the SPACE key is reserved, not the action), so F1 still reads tooltips.
            InputManager.Register("ui.tooltip", "Read tooltip", InputCategory.UI)
                .AddBinding(KeyCode.Space).AddBinding(KeyCode.F1);
            // Backslash: keyboard drag-and-drop — pick up the focused item, then place it on a slot
            // (the sighted drag; closing the screen clears any held item). Controls that participate
            // declare OnDrag; elsewhere the key reports there's nothing to drag.
            InputManager.Register("ui.drag", "Pick up / place item (drag)", InputCategory.UI)
                .AddBinding(KeyCode.Backslash);
            // Delete: remove the focused thing where a control supports it (an action-bar slot —
            // the sighted "drag it off the bar"); elsewhere the key reports nothing to remove.
            InputManager.Register("ui.delete", "Remove (clear slot)", InputCategory.UI)
                .AddBinding(KeyCode.Delete);
            // Home/End jump to the first/last item: a list's ends, a tree's current depth's ends, a
            // FlowSheet's very first/last cell regardless of region (and a live search's first/last hit).
            InputManager.Register("ui.home", "Jump to first item", InputCategory.UI).AddBinding(KeyCode.Home);
            InputManager.Register("ui.end", "Jump to last item", InputCategory.UI).AddBinding(KeyCode.End);
            // Ctrl+Up/Down jump between regions of a FlowSheet (handled only when focus is inside one).
            InputManager.Register("ui.regionPrev", "Previous sheet region", InputCategory.UI)
                .AddBinding(KeyCode.UpArrow, ctrl: true).Repeating();
            InputManager.Register("ui.regionNext", "Next sheet region", InputCategory.UI)
                .AddBinding(KeyCode.DownArrow, ctrl: true).Repeating();

            InputManager.Register("kingdom.next_tab", "Next kingdom tab", InputCategory.Kingdom,
                () => KingdomScreen.StepFocusedTab(1)).AddBinding(KeyCode.Tab, ctrl: true);
            InputManager.Register("kingdom.prev_tab", "Previous kingdom tab", InputCategory.Kingdom,
                () => KingdomScreen.StepFocusedTab(-1)).AddBinding(KeyCode.Tab, ctrl: true, shift: true);
            KingdomWorldMap.RegisterInput();
            InputManager.Register("kingdom.next_grid", "Next settlement grid", InputCategory.Kingdom,
                () => KingdomScreen.StepBuilderGrid(1)).AddBinding(KeyCode.RightArrow, ctrl: true);
            InputManager.Register("kingdom.prev_grid", "Previous settlement grid", InputCategory.Kingdom,
                () => KingdomScreen.StepBuilderGrid(-1)).AddBinding(KeyCode.LeftArrow, ctrl: true);
            InputManager.Register("kingdom.scan_grid_up", "Scan settlement grid up", InputCategory.SettlementGrid,
                () => KingdomBuilderNodes.Scan(GraphDir.Up)).AddBinding(KeyCode.UpArrow, shift: true);
            InputManager.Register("kingdom.scan_grid_down", "Scan settlement grid down", InputCategory.SettlementGrid,
                () => KingdomBuilderNodes.Scan(GraphDir.Down)).AddBinding(KeyCode.DownArrow, shift: true);
            InputManager.Register("kingdom.scan_grid_left", "Scan settlement grid left", InputCategory.SettlementGrid,
                () => KingdomBuilderNodes.Scan(GraphDir.Left)).AddBinding(KeyCode.LeftArrow, shift: true);
            InputManager.Register("kingdom.scan_grid_right", "Scan settlement grid right", InputCategory.SettlementGrid,
                () => KingdomBuilderNodes.Scan(GraphDir.Right)).AddBinding(KeyCode.RightArrow, shift: true);

            // ---- Exploration: the in-game world (live in ctx.ingame; shared chords - arrows, Enter,
            // Space, Escape, Backspace - are won by the HUD while it's focused, by these while not) ----
            // The cursor arrows have NO press handlers: movement modes POLL the held keys each frame as
            // one combined vector (CursorKeys), so held diagonals move diagonally instead of zigzagging.
            // Four cursor slots (the cursor refactor): primary W A S D, secondary Shift+W A S D,
            // tertiary arrows, quaternary Shift+arrows. Each slot has its own movement mode per
            // context in the Cursor settings tree (CursorSettings).
            InputManager.Register("explore.cursorUp", "Primary cursor up", InputCategory.Exploration)
                .AddBinding(KeyCode.W).Repeating().Grouped("cursor");
            InputManager.Register("explore.cursorDown", "Primary cursor down", InputCategory.Exploration)
                .AddBinding(KeyCode.S).Repeating().Grouped("cursor");
            InputManager.Register("explore.cursorLeft", "Primary cursor left", InputCategory.Exploration)
                .AddBinding(KeyCode.A).Repeating().Grouped("cursor");
            InputManager.Register("explore.cursorRight", "Primary cursor right", InputCategory.Exploration)
                .AddBinding(KeyCode.D).Repeating().Grouped("cursor");
            InputManager.Register("explore.secondaryUp", "Secondary cursor up", InputCategory.Exploration)
                .AddBinding(KeyCode.W, shift: true).Grouped("cursor");
            InputManager.Register("explore.secondaryDown", "Secondary cursor down", InputCategory.Exploration)
                .AddBinding(KeyCode.S, shift: true).Grouped("cursor");
            InputManager.Register("explore.secondaryLeft", "Secondary cursor left", InputCategory.Exploration)
                .AddBinding(KeyCode.A, shift: true).Grouped("cursor");
            InputManager.Register("explore.secondaryRight", "Secondary cursor right", InputCategory.Exploration)
                .AddBinding(KeyCode.D, shift: true).Grouped("cursor");
            InputManager.Register("explore.tertiaryUp", "Tertiary cursor up", InputCategory.Exploration)
                .AddBinding(KeyCode.UpArrow).Repeating().Grouped("cursor");
            InputManager.Register("explore.tertiaryDown", "Tertiary cursor down", InputCategory.Exploration)
                .AddBinding(KeyCode.DownArrow).Repeating().Grouped("cursor");
            InputManager.Register("explore.tertiaryLeft", "Tertiary cursor left", InputCategory.Exploration)
                .AddBinding(KeyCode.LeftArrow).Repeating().Grouped("cursor");
            InputManager.Register("explore.tertiaryRight", "Tertiary cursor right", InputCategory.Exploration)
                .AddBinding(KeyCode.RightArrow).Repeating().Grouped("cursor");
            InputManager.Register("explore.quaternaryUp", "Quaternary cursor up", InputCategory.Exploration)
                .AddBinding(KeyCode.UpArrow, shift: true).Grouped("cursor");
            InputManager.Register("explore.quaternaryDown", "Quaternary cursor down", InputCategory.Exploration)
                .AddBinding(KeyCode.DownArrow, shift: true).Grouped("cursor");
            InputManager.Register("explore.quaternaryLeft", "Quaternary cursor left", InputCategory.Exploration)
                .AddBinding(KeyCode.LeftArrow, shift: true).Grouped("cursor");
            InputManager.Register("explore.quaternaryRight", "Quaternary cursor right", InputCategory.Exploration)
                .AddBinding(KeyCode.RightArrow, shift: true).Grouped("cursor");
            // Our "left click": interact with the thing under the cursor. On the map screens, Enter is
            // the cursor's commit: local map plants the in-area cursor, world map acts on the point.
            InputManager.Register("explore.interact", "Interact at cursor", InputCategory.Exploration,
                Route(inArea: WrathAccess.Exploration.Scanner.InteractAtCursor,
                      localMap: WrathAccess.Exploration.LocalMapCursor.SyncWorldCursor,
                      worldMap: WrathAccess.Exploration.GlobalMapCursor.Interact,
                      tactical: WrathAccess.Exploration.TacticalReview.ClickCursorCell))
                .AddBinding(KeyCode.Return).AddBinding(KeyCode.KeypadEnter);
            // The game's pause toggle, matching its own Space binding. (A move queued while paused only
            // walks once unpaused.)
            InputManager.Register("explore.pause", "Toggle pause", InputCategory.Exploration,
                TogglePauseIfExploring).AddBinding(KeyCode.Space);
            // Y: "where am I" — the location's name (current section when it has one), indoors, and the
            // leader's compass region within the section's map bounds.
            InputManager.Register("explore.whereAmI", "Where am I", InputCategory.Exploration,
                Route(inArea: WrathAccess.Exploration.Scanner.AnnounceWhereAmI,
                      localMap: WrathAccess.Exploration.LocalMapCursor.WhereAmI)).AddBinding(KeyCode.Z);
            // X: describe the focused scanner object (its asset description); Shift+X: describe the
            // current room — our OWN authored descriptions, distinct from the game's examine text.
            // The map has no scanner target, so both describe the room at the map cursor there.
            InputManager.Register("explore.describe", "Describe scanner target", InputCategory.Exploration,
                Route(inArea: WrathAccess.Exploration.Scanner.DescribeTarget,
                      localMap: WrathAccess.Exploration.LocalMapCursor.DescribeRoom)).AddBinding(KeyCode.X);
            InputManager.Register("explore.describeRoom", "Describe room", InputCategory.Exploration,
                Route(inArea: WrathAccess.Exploration.Scanner.DescribeRoom,
                      localMap: WrathAccess.Exploration.LocalMapCursor.DescribeRoom)).AddBinding(KeyCode.X, shift: true);
            // Space: skip the current cutscene (the game's own skip — its Enter binding; we use Space so
            // Enter-after-dialogue can't blow through a scene). InGame so it's live while a cutscene holds
            // control; in normal play the Exploration Space (pause) shadows it.
            InputManager.Register("game.skipCutscene", "Skip cutscene", InputCategory.InGame,
                WrathAccess.Exploration.CutsceneSkip.Request).AddBinding(KeyCode.Space);
            // InGame (not Exploration): this must keep working when we DON'T have control — opening the
            // pause menu mid-cutscene/dialogue is a base in-game key, so it isn't gated off with movement.
            InputManager.Register("explore.cancelTargeting", "Cancel targeting / game menu", InputCategory.InGame,
                () =>
                {
                    if (WrathAccess.Exploration.Targeting.Aiming) { WrathAccess.Exploration.Targeting.Cancel(); return; }
                    // A crusade battle spell waiting for its target: drop it, as the game's right-click does.
                    if (WrathAccess.Exploration.TacticalModel.Active && Game.Instance?.SelectedAbilityHandler?.SelectedAbility != null)
                    {
                        Game.Instance.SelectedAbilityHandler.DropAbility();
                        Tts.Speak(Loc.T("tactical.target_cancelled"), interrupt: true);
                        return;
                    }
                    // Nothing to cancel → Escape opens the game's pause menu, exactly like the game's
                    // own Esc key (the handler toggles, and EscMenuScreen takes over while it's open).
                    Kingmaker.PubSubSystem.EventBus.RaiseEvent(
                        delegate(Kingmaker.PubSubSystem.IEscMenuHandler h) { h.HandleOpen(); });
                })
                .AddBinding(KeyCode.Escape);

            // Party selection - drives the game's real selection, which decides move-to-cursor's
            // single-vs-formation behaviour. Ctrl+A = whole party; Ctrl+1..6 = a single member.
            InputManager.Register("party.selectAll", "Select whole party", InputCategory.Exploration,
                WrathAccess.Exploration.PartySelection.SelectWholeParty).AddBinding(KeyCode.A, ctrl: true).Grouped("party");
            for (int i = 0; i < 6; i++)
            {
                int idx = i; // capture per-iteration for the closure
                InputManager.Register("party.select" + (i + 1), "Select party member " + (i + 1),
                    InputCategory.Exploration, () => WrathAccess.Exploration.PartySelection.SelectMember(idx))
                    .AddBinding(KeyCode.Alpha1 + i, ctrl: true).Grouped("party");
            }
            // The same keys inside the player's windows (inventory, character sheet, spellbook…): switch
            // whose window it is, as the window's own character list does. Windows category — in the
            // in-game screen the Exploration twin above comes first and wins.
            for (int i = 0; i < 6; i++)
            {
                int idx = i;
                InputManager.Register("window.selectMember" + (i + 1), "Show party member " + (i + 1) + " in the window",
                    InputCategory.Windows, () => WrathAccess.Screens.ServiceWindows.ShowMember(idx))
                    .AddBinding(KeyCode.Alpha1 + i, ctrl: true).Grouped("party");
            }
            // Hold position (H) / Stop (G): the game's own party commands (the in-game menu's Hold/Stop
            // buttons), toggled across the current selection. Both keys are free in our exploration set.
            InputManager.Register("party.hold", "Hold position", InputCategory.Exploration,
                WrathAccess.Exploration.PartySelection.ToggleHold).AddBinding(KeyCode.H).Grouped("party");
            InputManager.Register("party.stop", "Stop", InputCategory.Exploration,
                WrathAccess.Exploration.PartySelection.Stop).AddBinding(KeyCode.G).Grouped("party");
            // Stealth (Ctrl+S) / AI control (Ctrl+D): the action-bar sneak + AI toggles, on the selection.
            InputManager.Register("party.stealth", "Toggle stealth", InputCategory.Exploration,
                WrathAccess.Exploration.PartySelection.ToggleStealth).AddBinding(KeyCode.S, ctrl: true).Grouped("party");
            InputManager.Register("party.ai", "Toggle AI control", InputCategory.Exploration,
                WrathAccess.Exploration.PartySelection.ToggleAi).AddBinding(KeyCode.D, ctrl: true).Grouped("party");

            // Formation editor cursor (WASD), live only while the formation window's field is focused (the
            // FormationScreen claims the Formation category then). W/S = forward/back (north/south), A/D =
            // left/right (west/east). Routed to the focused screen's editor state (FocusedField).
            InputManager.Register("formation.cursorUp", "Move cursor forward", InputCategory.Formation,
                () => WrathAccess.Screens.FormationScreen.FocusedField?.MoveStep(0, 1))
                .AddBinding(KeyCode.W).Repeating().Grouped("formation");
            InputManager.Register("formation.cursorDown", "Move cursor back", InputCategory.Formation,
                () => WrathAccess.Screens.FormationScreen.FocusedField?.MoveStep(0, -1))
                .AddBinding(KeyCode.S).Repeating().Grouped("formation");
            InputManager.Register("formation.cursorLeft", "Move cursor left", InputCategory.Formation,
                () => WrathAccess.Screens.FormationScreen.FocusedField?.MoveStep(-1, 0))
                .AddBinding(KeyCode.A).Repeating().Grouped("formation");
            InputManager.Register("formation.cursorRight", "Move cursor right", InputCategory.Formation,
                () => WrathAccess.Screens.FormationScreen.FocusedField?.MoveStep(1, 0))
                .AddBinding(KeyCode.D).Repeating().Grouped("formation");
            // Continuous free glide (Shift+WASD): no-op handlers, polled via InputManager.Held in
            // FormationField.Tick (like the overlay "play while held" keys) — glides + cues + reads on release.
            InputManager.Register("formation.glideUp", "Glide cursor forward", InputCategory.Formation,
                () => { }).AddBinding(KeyCode.W, shift: true).Grouped("formation");
            InputManager.Register("formation.glideDown", "Glide cursor back", InputCategory.Formation,
                () => { }).AddBinding(KeyCode.S, shift: true).Grouped("formation");
            InputManager.Register("formation.glideLeft", "Glide cursor left", InputCategory.Formation,
                () => { }).AddBinding(KeyCode.A, shift: true).Grouped("formation");
            InputManager.Register("formation.glideRight", "Glide cursor right", InputCategory.Formation,
                () => { }).AddBinding(KeyCode.D, shift: true).Grouped("formation");
            // Comma / Shift+Comma: jump the cursor to the next / previous member.
            InputManager.Register("formation.cycleNext", "Next member", InputCategory.Formation,
                () => WrathAccess.Screens.FormationScreen.FocusedField?.CycleMember(1))
                .AddBinding(KeyCode.Comma).Repeating().Grouped("formation");
            InputManager.Register("formation.cyclePrev", "Previous member", InputCategory.Formation,
                () => WrathAccess.Screens.FormationScreen.FocusedField?.CycleMember(-1))
                .AddBinding(KeyCode.Comma, shift: true).Repeating().Grouped("formation");
            // Slash: move the cursor onto the reviewed member (like exploration's plant-cursor-on-review).
            InputManager.Register("formation.cursorToReview", "Cursor to reviewed member", InputCategory.Formation,
                () => WrathAccess.Screens.FormationScreen.FocusedField?.JumpToReviewed())
                .AddBinding(KeyCode.Slash).Grouped("formation");
            // C: jump the cursor to the formation centre (0, 0).
            InputManager.Register("formation.center", "Cursor to centre", InputCategory.Formation,
                () => WrathAccess.Screens.FormationScreen.FocusedField?.CenterCursor())
                .AddBinding(KeyCode.C).Grouped("formation");
            // Ctrl+1..6: grab that party member straight away (then move + Enter to place).
            for (int i = 0; i < 6; i++)
            {
                int idx = i; // capture per-iteration for the closure
                InputManager.Register("formation.pickMember" + (i + 1), "Pick up member " + (i + 1),
                    InputCategory.Formation,
                    () => WrathAccess.Screens.FormationScreen.FocusedField?.PickMember(idx))
                    .AddBinding(KeyCode.Alpha1 + i, ctrl: true).Grouped("formation");
            }

            // Ctrl+T: toggle the game's combat mode (real-time-with-pause <-> turn-based). Ctrl+T is free
            // in normal play (the game's Ctrl+T "LocalTeleport" is a cheat-only binding).
            InputManager.Register("combat.toggleMode", "Toggle turn-based / real-time", InputCategory.Exploration,
                ToggleCombatMode).AddBinding(KeyCode.T, ctrl: true).Grouped("combat");
            // Turn-based status: the acting unit's action economy + remaining movement.
            InputManager.Register("combat.status", "Combat status: actions and movement", InputCategory.Exploration,
                WrathAccess.Exploration.CombatMode.AnnounceStatus).AddBinding(KeyCode.R).Grouped("combat");

            // Exploration scanner: a categorized, distance-sorted list of things in the current area.
            // On the world map the same keys browse its point list (the map screens Route by context).
            InputManager.Register("scan.itemNext", "Next item", InputCategory.Exploration,
                Route(inArea: WrathAccess.Exploration.Scanner.NextItem,
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.NextItem))
                .AddBinding(KeyCode.PageDown).Repeating().Grouped("scanner");
            InputManager.Register("scan.itemPrev", "Previous item", InputCategory.Exploration,
                Route(inArea: WrathAccess.Exploration.Scanner.PrevItem,
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.PrevItem))
                .AddBinding(KeyCode.PageUp).Repeating().Grouped("scanner");
            InputManager.Register("scan.categoryNext", "Next category", InputCategory.Exploration,
                Route(inArea: WrathAccess.Exploration.Scanner.NextCategory,
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.NextCategory))
                .AddBinding(KeyCode.PageDown, ctrl: true).Repeating().Grouped("scanner");
            InputManager.Register("scan.categoryPrev", "Previous category", InputCategory.Exploration,
                Route(inArea: WrathAccess.Exploration.Scanner.PrevCategory,
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.PrevCategory))
                .AddBinding(KeyCode.PageUp, ctrl: true).Repeating().Grouped("scanner");
            InputManager.Register("scan.subcategoryNext", "Next subcategory", InputCategory.Exploration,
                WrathAccess.Exploration.Scanner.NextSubcategory).AddBinding(KeyCode.PageDown, shift: true).Repeating().Grouped("scanner");
            InputManager.Register("scan.subcategoryPrev", "Previous subcategory", InputCategory.Exploration,
                WrathAccess.Exploration.Scanner.PrevSubcategory).AddBinding(KeyCode.PageUp, shift: true).Repeating().Grouped("scanner");
            // Home and Slash: plant the movement cursor ON the review target (the explicit opt-in jump).
            InputManager.Register("scan.cursorToItem", "Move cursor to review target", InputCategory.Exploration,
                Route(inArea: WrathAccess.Exploration.Scanner.CursorToSelected,
                      localMap: WrathAccess.Exploration.LocalMapCursor.JumpToReview,
                      worldMap: WrathAccess.Exploration.GlobalMapCursor.JumpToReview,
                      tactical: WrathAccess.Exploration.TacticalReview.JumpToReview))
                .AddBinding(KeyCode.Home).AddBinding(KeyCode.Slash).Grouped("scanner");
            InputManager.Register("scan.announceCursor", "Announce cursor position or route distance", InputCategory.Exploration,
                Route(inArea: WrathAccess.Exploration.Scanner.AnnounceCursor,
                      localMap: WrathAccess.Exploration.LocalMapCursor.Announce,
                      worldMap: WrathAccess.Exploration.GlobalMapRoute.AnnounceDistance))
                .AddBinding(KeyCode.K).Grouped("scanner");
            InputManager.Register("scan.announceParty", "Announce party or route directions", InputCategory.Exploration,
                Route(inArea: WrathAccess.Exploration.Scanner.AnnounceParty,
                      worldMap: WrathAccess.Exploration.GlobalMapRoute.AnnounceDirections))
                .AddBinding(KeyCode.K, shift: true).Grouped("scanner");
            InputManager.Register("scan.interact", "Interact with item", InputCategory.Exploration,
                Route(inArea: WrathAccess.Exploration.Scanner.InteractSelected,
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.Interact,
                      tactical: WrathAccess.Exploration.TacticalReview.ClickReview))
                .AddBinding(KeyCode.I).Grouped("scanner");
            // Inspect: open the game's unit Inspect window (only if the unit actually has one). Y inspects the
            // review-cursor unit; ' inspects the unit the movement cursor is over. (Where am I moved to X.)
            InputManager.Register("inspect.review", "Inspect review-cursor unit", InputCategory.Exploration,
                Route(inArea: WrathAccess.Exploration.Inspect.Review,
                      localMap: WrathAccess.Exploration.Inspect.Review,
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.InspectReview, // the army's info window
                      tactical: WrathAccess.Exploration.TacticalReview.InspectReview))
                .AddBinding(KeyCode.Y).Grouped("scanner");
            InputManager.Register("inspect.cursor", "Inspect unit under cursor", InputCategory.Exploration,
                WrathAccess.Exploration.Inspect.AtCursor).AddBinding(KeyCode.Quote).Grouped("scanner");
            InputManager.Register("scan.moveToCursor", "Move to cursor", InputCategory.Exploration,
                Route(inArea: WrathAccess.Exploration.Scanner.MoveToCursor,
                      localMap: WrathAccess.Exploration.LocalMapCursor.MoveParty))
                .AddBinding(KeyCode.Backspace).Grouped("scanner");
            InputManager.Register("scan.debugShowAll", "Toggle show all (debug)", InputCategory.Exploration,
                WrathAccess.Exploration.Scanner.ToggleDebugShowAll).AddBinding(KeyCode.F11).Grouped("scanner");
            InputManager.Register("scan.debugDumpNames", "Dump object names to log (debug)", InputCategory.Exploration,
                WrathAccess.Exploration.Scanner.DumpObjectNames).AddBinding(KeyCode.F10).Grouped("scanner");
            InputManager.Register("scan.debugAreaParts", "Read area parts (debug)", InputCategory.Exploration,
                WrathAccess.Exploration.Scanner.DebugDumpAreaParts).AddBinding(KeyCode.F9, ctrl: true).Grouped("scanner");

            // Buffers (review channels — see WrathAccess.Buffers): Alt+Left/Right cycle between buffers,
            // Alt+Up/Down move through the current buffer's lines. Alt+arrows are otherwise unused; live in
            // the Exploration category (in a game, exploring or HUD-focused). v1 = the selected-unit and
            // review-unit buffers (name, HP, AC, then all buffs/debuffs).
            InputManager.Register("buffer.bufferPrev", "Buffer: previous buffer", InputCategory.Exploration,
                WrathAccess.Buffers.BufferControls.PrevBuffer).AddBinding(KeyCode.LeftArrow, alt: true).Repeating().Grouped("buffers");
            InputManager.Register("buffer.bufferNext", "Buffer: next buffer", InputCategory.Exploration,
                WrathAccess.Buffers.BufferControls.NextBuffer).AddBinding(KeyCode.RightArrow, alt: true).Repeating().Grouped("buffers");
            InputManager.Register("buffer.itemPrev", "Buffer: previous line", InputCategory.Exploration,
                WrathAccess.Buffers.BufferControls.PrevItem).AddBinding(KeyCode.UpArrow, alt: true).Repeating().Grouped("buffers");
            InputManager.Register("buffer.itemNext", "Buffer: next line", InputCategory.Exploration,
                WrathAccess.Buffers.BufferControls.NextItem).AddBinding(KeyCode.DownArrow, alt: true).Repeating().Grouped("buffers");
            WrathAccess.Buffers.BufferManager.Instance.RegisterDefaults();

            // Camera (low-vision aid): pan / rotate / follow, replicating the game's own camera controls.
            // Alt+WASD pan, Alt+Q/E rotate, Alt+F follow the selected character. Exploration category, so they
            // are live in an area while we have control and dead in cutscene / dialogue / menus / world map -
            // exactly where the game itself lets the camera move. Pan/rotate repeat while held.
            InputManager.Register("camera.panUp", "Pan up", InputCategory.Exploration,
                WrathAccess.Exploration.CameraControls.PanUp).AddBinding(KeyCode.W, alt: true).Repeating().Grouped("camera");
            InputManager.Register("camera.panDown", "Pan down", InputCategory.Exploration,
                WrathAccess.Exploration.CameraControls.PanDown).AddBinding(KeyCode.S, alt: true).Repeating().Grouped("camera");
            InputManager.Register("camera.panLeft", "Pan left", InputCategory.Exploration,
                WrathAccess.Exploration.CameraControls.PanLeft).AddBinding(KeyCode.A, alt: true).Repeating().Grouped("camera");
            InputManager.Register("camera.panRight", "Pan right", InputCategory.Exploration,
                WrathAccess.Exploration.CameraControls.PanRight).AddBinding(KeyCode.D, alt: true).Repeating().Grouped("camera");
            InputManager.Register("camera.rotateLeft", "Rotate left", InputCategory.Exploration,
                WrathAccess.Exploration.CameraControls.RotateLeft).AddBinding(KeyCode.Q, alt: true).Repeating().Grouped("camera");
            InputManager.Register("camera.rotateRight", "Rotate right", InputCategory.Exploration,
                WrathAccess.Exploration.CameraControls.RotateRight).AddBinding(KeyCode.E, alt: true).Repeating().Grouped("camera");
            InputManager.Register("camera.follow", "Follow selected character", InputCategory.Exploration,
                WrathAccess.Exploration.CameraControls.Follow).AddBinding(KeyCode.F, alt: true).Grouped("camera");
            // Alt+C (Alt+F is taken by follow): read the game's spinning HUD compass — camera facing in
            // the world frame + the widget's needle offset from map north. Orientation groundwork for
            // the future rotatable cursor/listener.
            InputManager.Register("camera.compass", "Read compass (camera facing)", InputCategory.Exploration,
                WrathAccess.Exploration.CameraControls.AnnounceCompass).AddBinding(KeyCode.C, alt: true).Grouped("camera");
            // Zoom through the game's own zoom (its speed and clamps) — works in both camera modes.
            InputManager.Register("camera.zoomIn", "Zoom in", InputCategory.Exploration,
                WrathAccess.Exploration.CameraControls.ZoomIn).AddBinding(KeyCode.PageUp, alt: true).Repeating().Grouped("camera");
            InputManager.Register("camera.zoomOut", "Zoom out", InputCategory.Exploration,
                WrathAccess.Exploration.CameraControls.ZoomOut).AddBinding(KeyCode.PageDown, alt: true).Repeating().Grouped("camera");
            // Alt+R: reset orientation — the listener faces north again, the follow-cursor arrangement
            // (offsets, relative angle) zeroes, or in normal camera mode the game's own camera reset runs.
            InputManager.Register("camera.reset", "Reset camera and facing", InputCategory.Exploration,
                WrathAccess.Exploration.CameraFollowCursor.Reset).AddBinding(KeyCode.R, alt: true).Grouped("camera");

            // Action-bar hotkeys: one rebindable action per slot of the game's three 14-slot rows
            // (row 1 = the main bar, rows 2/3 = the "additional" rows). Defaults mirror the game's
            // own action-bar-button-N bindings (VERIFY LIVE: ActionBarHotkeyDefaults); unbound slots
            // stay rebindable from the Input tab.
            for (int row = 0; row < WrathAccess.Exploration.ActionBarHotkeys.Rows; row++)
                for (int slot = 0; slot < WrathAccess.Exploration.ActionBarHotkeys.PerRow; slot++)
                {
                    int r = row, sl = slot;
                    var act = InputManager.Register(WrathAccess.Exploration.ActionBarHotkeys.Key(row, slot),
                        row == 0 ? "Action bar slot " + (slot + 1) : "Action bar row " + (row + 1) + " slot " + (slot + 1),
                        InputCategory.Exploration, () => WrathAccess.Exploration.ActionBarHotkeys.Use(r, sl)).Grouped("actionbar");
                    var def = ActionBarHotkeyDefault(row, slot);
                    if (def.HasValue) act.AddBinding(def.Value.key, ctrl: def.Value.ctrl, shift: def.Value.shift, alt: def.Value.alt);
                }
            // Q/E: turn the LISTENER's facing CONTINUOUSLY while held (person-frame: "turn right" =
            // facing yaw increases; independent of the camera). No handler — ListenerFrame.Tick polls
            // the held state each frame. Shift+Q/E snap to the next 45° step. Movement, spatial pans,
            // wall tones and the game-audio ears all rotate with it; bearings stay world-aligned.
            InputManager.Register("explore.turnLeft", "Turn listener left", InputCategory.Exploration)
                .AddBinding(KeyCode.Q).Grouped("cursor");
            InputManager.Register("explore.turnRight", "Turn listener right", InputCategory.Exploration)
                .AddBinding(KeyCode.E).Grouped("cursor");
            InputManager.Register("explore.turnLeft45", "Turn listener left 45 degrees", InputCategory.Exploration,
                WrathAccess.Exploration.ListenerFrame.StepLeft).AddBinding(KeyCode.Q, shift: true).Repeating().Grouped("cursor");
            InputManager.Register("explore.turnRight45", "Turn listener right 45 degrees", InputCategory.Exploration,
                WrathAccess.Exploration.ListenerFrame.StepRight).AddBinding(KeyCode.E, shift: true).Repeating().Grouped("cursor");

            // Service-window hotkeys (InputCategory.Windows): open character sheet / inventory / spellbook /
            // journal directly. Live in an area (while we have control) AND on the world map, via the game's
            // own EventBus open path, which routes to whichever ServiceWindowsVM is active (in-area or
            // global-map) and toggles the window. Ctrl chords, to avoid the game's plain-letter hotkeys.
            InputManager.Register("window.character", "Open character sheet", InputCategory.Windows,
                () => OpenWindow(ServiceWindowsType.CharacterInfo)).AddBinding(KeyCode.C, ctrl: true);
            InputManager.Register("window.inventory", "Open inventory", InputCategory.Windows,
                () => OpenWindow(ServiceWindowsType.Inventory)).AddBinding(KeyCode.I, ctrl: true);
            InputManager.Register("window.spellbook", "Open spellbook", InputCategory.Windows,
                () => OpenWindow(ServiceWindowsType.Spellbook)).AddBinding(KeyCode.B, ctrl: true);
            InputManager.Register("window.journal", "Open journal", InputCategory.Windows,
                () => OpenWindow(ServiceWindowsType.Journal)).AddBinding(KeyCode.J, ctrl: true);
            // Ctrl+V (map View) — Ctrl+M is the mod settings menu, Ctrl+L is the log below.
            InputManager.Register("window.map", "Open map", InputCategory.Windows,
                () => OpenWindow(ServiceWindowsType.LocalMap)).AddBinding(KeyCode.V, ctrl: true);
            // Ctrl+L (Log) — the mod's log review screen (channel tabs + history), same as the HUD's
            // Log button; toggles like the other window keys.
            InputManager.Register("window.log", "Open log", InputCategory.Windows,
                WrathAccess.Screens.ModLogScreen.Toggle).AddBinding(KeyCode.L, ctrl: true);
            // Ctrl+R (Rest) — the same one-action flow as the HUD menu's Rest button: arms the game's
            // rest-marker targeting (its gates apply), then the cursor aims and Enter places the camp.
            InputManager.Register("explore.rest", "Rest", InputCategory.Exploration, () =>
                WrathAccess.Exploration.Targeting.BeginRest(TextUtil.StripRichText(
                    Kingmaker.Blueprints.Root.Strings.UIStrings.Instance.InGameMenuTexts.RestText)))
                .AddBinding(KeyCode.R, ctrl: true).Grouped("party");

            // ---- World map: like the local map, the world-map screen REUSES the shared Exploration
            // actions (movement, PageUp/Down browse, review cycles, I travel, Enter/K/C//) — Route()d
            // to the GlobalMap systems by screen. Escape opens the game menu even while the
            // unfocused cursor owns the keys (the screen's Back action requires focus).
            InputManager.Register("worldmap.enemyArmyRadar", "Open Enemy Army Radar", InputCategory.WorldMap,
                EnemyArmyRadarScreen.Open).AddBinding(KeyCode.E, ctrl: true);
            InputManager.Register("worldmap.escape", "Open menu", InputCategory.WorldMap,
                () => Kingmaker.PubSubSystem.EventBus.RaiseEvent(delegate (Kingmaker.PubSubSystem.IEscMenuHandler h) { h.HandleOpen(); }))
                .AddBinding(KeyCode.Escape).Grouped("worldmap");

            // ---- Local map screen: the map REUSES the shared Exploration actions (movement, review,
            // Enter/Backspace, K/Z/X, Home//), Route()d to the map systems by whichever screen is up —
            // one binding set, one mental model. Only the window-close key is map-specific: Escape must
            // CLOSE the window (not open the game menu), even while the unfocused cursor owns the keys.
            InputManager.Register("localmap.escape", "Close map", InputCategory.LocalMap,
                WrathAccess.Screens.LocalMapScreen.Close).AddBinding(KeyCode.Escape).Grouped("localmap");

            // Area overlays: swappable spatial views. Arrows drive the active overlay's cursor (see the
            // explore.cursor* actions above).
            InputManager.Register("overlay.cycle", "Cycle area overlay", InputCategory.Exploration,
                OverlayManager.Cycle).AddBinding(KeyCode.O, ctrl: true).Grouped("overlays");
            // Per-system play mode: Ctrl+F1/F2 cycle wall-tones / sonar through Off / When moving / Continuous
            // on the engaged overlay; Shift+F1/F2 force the system on while held (polled in OverlayManager.Tick).
            InputManager.Register("overlay.cycleWalltones", "Wall tones: cycle mode", InputCategory.Exploration,
                () => OverlayManager.CycleMode("walltones")).AddBinding(KeyCode.F1, ctrl: true).Grouped("overlays");
            InputManager.Register("overlay.cycleSonar", "Sonar: cycle mode", InputCategory.Exploration,
                () => OverlayManager.CycleMode("sonar")).AddBinding(KeyCode.F2, ctrl: true).Grouped("overlays");
            InputManager.Register("overlay.holdWalltones", "Wall tones: play while held", InputCategory.Exploration,
                () => { }).AddBinding(KeyCode.F1, shift: true).Grouped("overlays"); // polled via InputManager.Held
            InputManager.Register("overlay.holdSonar", "Sonar: play while held", InputCategory.Exploration,
                () => { }).AddBinding(KeyCode.F2, shift: true).Grouped("overlays"); // polled via InputManager.Held
            // C is "cursor back to the party" in every context: the in-area overlay cursor, and each
            // map screen's own cursor (Route by screen — one binding, one mental model).
            InputManager.Register("overlay.recenter", "Overlay: recenter on player", InputCategory.Exploration,
                Route(inArea: OverlayManager.Recenter,
                      localMap: WrathAccess.Exploration.LocalMapCursor.Recenter,
                      worldMap: WrathAccess.Exploration.GlobalMapCursor.Recenter,
                      tactical: OverlayManager.Recenter)).AddBinding(KeyCode.C).Grouped("overlays");
            InputManager.Register("overlay.announce", "Overlay: announce cursor", InputCategory.Exploration,
                OverlayManager.AnnounceCurrent).AddBinding(KeyCode.Keypad5).Grouped("overlays");
            InputManager.Register("overlay.descend", "Overlay: follow surface down", InputCategory.Exploration,
                () => OverlayManager.VerticalFollow(-1)).AddBinding(KeyCode.Period, ctrl: true).Grouped("overlays");
            InputManager.Register("overlay.ascend", "Overlay: follow surface up", InputCategory.Exploration,
                () => OverlayManager.VerticalFollow(1)).AddBinding(KeyCode.Comma, ctrl: true).Grouped("overlays");

            // The review cursor: cycle nearby things by group — closest first from the movement cursor,
            // which NEVER moves (look around while holding position). Shift = cycle backward. The landing
            // becomes the scanner selection, so I interacts with it and Home plants the cursor on it.
            // The same keys review each MAP's content on the map screens (Route): local map = party /
            // units / markers, world map = armies / reachable / connected / all points.
            InputManager.Register("review.nextParty", "Review next party member", InputCategory.Exploration,
                Route(inArea: () => WrathAccess.Exploration.Scanner.CycleReview(WrathAccess.Exploration.ReviewGroup.Party, 1),
                      localMap: () => WrathAccess.Exploration.LocalMapReview.Cycle(WrathAccess.Exploration.LocalMapReview.Group.Party, 1),
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.AllyNext,
                      tactical: WrathAccess.Exploration.TacticalReview.OwnNext))
                .AddBinding(KeyCode.Comma).Repeating().Grouped("review");
            InputManager.Register("review.prevParty", "Review previous party member", InputCategory.Exploration,
                Route(inArea: () => WrathAccess.Exploration.Scanner.CycleReview(WrathAccess.Exploration.ReviewGroup.Party, -1),
                      localMap: () => WrathAccess.Exploration.LocalMapReview.Cycle(WrathAccess.Exploration.LocalMapReview.Group.Party, -1),
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.AllyPrev,
                      tactical: WrathAccess.Exploration.TacticalReview.OwnPrev))
                .AddBinding(KeyCode.Comma, shift: true).Repeating().Grouped("review");
            InputManager.Register("review.nextEnemy", "Review next enemy", InputCategory.Exploration,
                Route(inArea: () => WrathAccess.Exploration.Scanner.CycleReview(WrathAccess.Exploration.ReviewGroup.Enemies, 1),
                      localMap: () => WrathAccess.Exploration.LocalMapReview.Cycle(WrathAccess.Exploration.LocalMapReview.Group.Enemies, 1),
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.EnemyNext,
                      tactical: WrathAccess.Exploration.TacticalReview.EnemyNext))
                .AddBinding(KeyCode.Period).Repeating().Grouped("review");
            InputManager.Register("review.prevEnemy", "Review previous enemy", InputCategory.Exploration,
                Route(inArea: () => WrathAccess.Exploration.Scanner.CycleReview(WrathAccess.Exploration.ReviewGroup.Enemies, -1),
                      localMap: () => WrathAccess.Exploration.LocalMapReview.Cycle(WrathAccess.Exploration.LocalMapReview.Group.Enemies, -1),
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.EnemyPrev,
                      tactical: WrathAccess.Exploration.TacticalReview.EnemyPrev))
                .AddBinding(KeyCode.Period, shift: true).Repeating().Grouped("review");
            InputManager.Register("review.nextNeutral", "Review next neutral", InputCategory.Exploration,
                Route(inArea: () => WrathAccess.Exploration.Scanner.CycleReview(WrathAccess.Exploration.ReviewGroup.Neutrals, 1),
                      localMap: () => WrathAccess.Exploration.LocalMapReview.Cycle(WrathAccess.Exploration.LocalMapReview.Group.Neutrals, 1),
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.ReachableNext))
                .AddBinding(KeyCode.N).Repeating().Grouped("review");
            InputManager.Register("review.prevNeutral", "Review previous neutral", InputCategory.Exploration,
                Route(inArea: () => WrathAccess.Exploration.Scanner.CycleReview(WrathAccess.Exploration.ReviewGroup.Neutrals, -1),
                      localMap: () => WrathAccess.Exploration.LocalMapReview.Cycle(WrathAccess.Exploration.LocalMapReview.Group.Neutrals, -1),
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.ReachablePrev))
                .AddBinding(KeyCode.N, shift: true).Repeating().Grouped("review");
            InputManager.Register("review.nextOther", "Review next object", InputCategory.Exploration,
                Route(inArea: () => WrathAccess.Exploration.Scanner.CycleReview(WrathAccess.Exploration.ReviewGroup.Others, 1),
                      localMap: () => WrathAccess.Exploration.LocalMapReview.Cycle(WrathAccess.Exploration.LocalMapReview.Group.Exits, 1),
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.ConnectedNext))
                .AddBinding(KeyCode.M).Repeating().Grouped("review");
            // L / Shift+L: cycle the unexplored-space frontier (where the map can still grow). Then
            // Slash plants the cursor there as with any reviewed thing; the review cue tones as usual.
            InputManager.Register("review.nextUnexplored", "Review next unexplored space", InputCategory.Exploration,
                () => WrathAccess.Exploration.Scanner.CycleReview(WrathAccess.Exploration.ReviewGroup.Unexplored, 1))
                .AddBinding(KeyCode.L).Repeating().Grouped("review");
            InputManager.Register("review.prevUnexplored", "Review previous unexplored space", InputCategory.Exploration,
                () => WrathAccess.Exploration.Scanner.CycleReview(WrathAccess.Exploration.ReviewGroup.Unexplored, -1))
                .AddBinding(KeyCode.L, shift: true).Repeating().Grouped("review");
            // Alt+B: the bookmarks screen (pin the position / the reviewed object; list + delete).
            InputManager.Register("bookmark.open", "Open bookmarks", InputCategory.Exploration,
                () => WrathAccess.Screens.BookmarkScreen.Toggle())
                .AddBinding(KeyCode.B, alt: true).Grouped("review");
            // Alt+1..6: review party member N — the review cursor jumps to them as if cycled to;
            // repeats walk their pets/mounts (the Ctrl+N ring, minus the commandable gate).
            for (int i = 0; i < 6; i++)
            {
                int idx = i;
                InputManager.Register("review.target" + (i + 1), "Review party member " + (i + 1), InputCategory.Exploration,
                    () => WrathAccess.Exploration.Scanner.ReviewPartyMember(idx))
                    .AddBinding(KeyCode.Alpha1 + i, alt: true).Grouped("review");
            }
            // J / Shift+J: STRATEGIC hints — enemy spawn points and enemy objectives (StrategicModel; an
            // Enhancements toggle). In-area only: the maps have no strategic layer.
            InputManager.Register("review.nextStrategic", "Review next strategic point", InputCategory.Exploration,
                () => WrathAccess.Exploration.Scanner.CycleReview(WrathAccess.Exploration.ReviewGroup.Strategic, 1))
                .AddBinding(KeyCode.J).Repeating().Grouped("review");
            InputManager.Register("review.prevStrategic", "Review previous strategic point", InputCategory.Exploration,
                () => WrathAccess.Exploration.Scanner.CycleReview(WrathAccess.Exploration.ReviewGroup.Strategic, -1))
                .AddBinding(KeyCode.J, shift: true).Repeating().Grouped("review");
            InputManager.Register("review.prevOther", "Review previous object", InputCategory.Exploration,
                Route(inArea: () => WrathAccess.Exploration.Scanner.CycleReview(WrathAccess.Exploration.ReviewGroup.Others, -1),
                      localMap: () => WrathAccess.Exploration.LocalMapReview.Cycle(WrathAccess.Exploration.LocalMapReview.Group.Exits, -1),
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.ConnectedPrev))
                .AddBinding(KeyCode.M, shift: true).Repeating().Grouped("review");
            // B / Shift+B: in-area = BYSTANDERS (bark-only / silent background neutrals — the
            // significant ones stay on N); on the maps = points of interest (the local map's marker
            // cycle, the world map's all-points cycle — annotations, not world objects).
            InputManager.Register("review.nextPoi", "Review next bystander / point of interest", InputCategory.Exploration,
                Route(inArea: () => WrathAccess.Exploration.Scanner.CycleReview(WrathAccess.Exploration.ReviewGroup.Bystanders, 1),
                      localMap: () => WrathAccess.Exploration.LocalMapReview.Cycle(WrathAccess.Exploration.LocalMapReview.Group.Markers, 1),
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.AllNext))
                .AddBinding(KeyCode.B).Repeating().Grouped("review");
            InputManager.Register("review.prevPoi", "Review previous bystander / point of interest", InputCategory.Exploration,
                Route(inArea: () => WrathAccess.Exploration.Scanner.CycleReview(WrathAccess.Exploration.ReviewGroup.Bystanders, -1),
                      localMap: () => WrathAccess.Exploration.LocalMapReview.Cycle(WrathAccess.Exploration.LocalMapReview.Group.Markers, -1),
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.AllPrev))
                .AddBinding(KeyCode.B, shift: true).Repeating().Grouped("review");
            InputManager.Register("review.nextExit", "Review next room exit", InputCategory.Exploration,
                () => WrathAccess.Exploration.Scanner.CycleRoomExits(1))
                .AddBinding(KeyCode.V).Repeating().Grouped("review");
            InputManager.Register("review.prevExit", "Review previous room exit", InputCategory.Exploration,
                () => WrathAccess.Exploration.Scanner.CycleRoomExits(-1))
                .AddBinding(KeyCode.V, shift: true).Repeating().Grouped("review");
            // Semicolon = ping the review target from the movement cursor: one of four sight/route
            // cues (blocked sight / sighted-but-unreachable / route-around / straight line).
            InputManager.Register("review.ping", "Ping review object", InputCategory.Exploration,
                Route(inArea: WrathAccess.Exploration.Scanner.PingReview,
                      worldMap: WrathAccess.Exploration.GlobalMapScanner.PingReview))
                .AddBinding(KeyCode.Semicolon).Grouped("review");
        }
        /// <summary>The game's default action-bar hotkeys per row/slot (null = unbound), read live
        /// from <c>SettingsRoot.Controls.Keybindings.ActionBar</c> (2026-09-02): 1..9, 0, minus,
        /// equals for the first twelve slots of each row — bare for the main row, Ctrl for the
        /// first additional row, Shift for the second; slots 13/14 unbound. Our row 2 stays UNBOUND
        /// by default: Ctrl+1..6 is the party-selection chord (same Exploration category), and the
        /// game's Ctrl row would shadow it. Rebindable from the Input tab.</summary>
        private static (KeyCode key, bool ctrl, bool shift, bool alt)? ActionBarHotkeyDefault(int row, int slot)
        {
            if (row == 1) return null;
            KeyCode[] keys = { KeyCode.Alpha1, KeyCode.Alpha2, KeyCode.Alpha3, KeyCode.Alpha4, KeyCode.Alpha5, KeyCode.Alpha6,
                KeyCode.Alpha7, KeyCode.Alpha8, KeyCode.Alpha9, KeyCode.Alpha0, KeyCode.Minus, KeyCode.Equals };
            if (slot >= keys.Length) return null;
            return (keys[slot], false, row == 2, false);
        }

    }
}
