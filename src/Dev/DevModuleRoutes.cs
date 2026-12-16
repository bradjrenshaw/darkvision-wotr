#if DEBUG
using System;
using System.Text;
using System.Threading;
using WrathAccess.Input;
using WrathAccess.UI;

namespace WrathAccess.Dev
{
    /// <summary>
    /// The MODULE's routes on the host's dev server — everything that calls module types (/gui,
    /// /input, /loadsave) plus the /speech tap wiring. Registered from the module's Load, removed
    /// in its Dispose, so a hot-reload swaps the handlers along with the code they call.
    /// </summary>
    internal static class DevModuleRoutes
    {
        public static void Register()
        {
            var s = DevServer.Instance;
            WrathAccess.Speech.SpeechManager.Observer = s.TapSpeech;
            s.RegisterRoute("/gui", (method, body, query) => s.OnMain(() => GuiInspector.Dump()));
            s.RegisterRoute("/input", (method, body, query) =>
            {
                string verb = (body ?? "").Trim();
                return s.OnMain(() => Inject(verb));
            });
            s.RegisterRoute("/loadsave", (method, body, query) => LoadSave(body));
            // Asset-only refresh (locale tables + assets/descriptions curation) without a module
            // reload — the rooms-ritual loop deploys prose, not code. Main thread: the caches are
            // read by the frame loop.
            s.RegisterRoute("/assets", (method, body, query) => s.OnMain(RefreshAssets));
            // Other mods' IMGUI as captured: GET dumps the trees; POST "on"/"off" keeps the recorder
            // running with no mod window screen attached (to look at a window we have no host for).
            s.RegisterRoute("/imgui", (method, body, query) => s.OnMain(() =>
            {
                string verb = (body ?? "").Trim();
                if (verb == "on") { WrathAccess.ModUI.ModUi.DevHold = true; return "imgui capture held on" + System.Environment.NewLine; }
                if (verb == "off") { WrathAccess.ModUI.ModUi.DevHold = false; return "imgui capture hold released" + System.Environment.NewLine; }
                // "text:<value>" types into the first text field on screen (the in-game text entry
                // reads the real keyboard, which the dev driver can't press).
                if (verb.StartsWith("text:")) return WrathAccess.ModUI.Imgui.ImguiDump.TypeIntoFirstField(verb.Substring(5));
                return WrathAccess.ModUI.Imgui.ImguiDump.All(verb);
            }));
            // The events-redesign tracer (docs/design/events-system.md, phase 0): POST on / off /
            // verbose / quiet / mark:<text>; GET (or anything else) = status and the trace file's path.
            s.RegisterRoute("/trace", (method, body, query) => s.OnMain(() =>
            {
                string verb = (body ?? "").Trim();
                string result;
                if (verb == "on") result = EventTracer.Start();
                else if (verb == "off") result = EventTracer.Stop();
                else if (verb == "verbose") { EventTracer.Verbose = true; result = "bookkeeping rules included"; }
                else if (verb == "quiet") { EventTracer.Verbose = false; result = "bookkeeping rules left out"; }
                else if (verb.StartsWith("mark:")) result = EventTracer.Mark(verb.Substring(5));
                else result = EventTracer.Status();
                return result + System.Environment.NewLine;
            }));
            // The events pipeline's history: what happened, whether it was spoken and why not.
            // GET or POST <n> = the newest n entries (default 40); POST clear; POST state = which
            // settings apply now; POST raise:<type id>:<text> = inject a game message of that type;
            // POST sim:<scenario>[:enemy] = a made-up attack, spell or death (see EventSim).
            // POST presets = try every option against every event preset (see PresetCheck).
            s.RegisterRoute("/events", (method, body, query) => s.OnMain(() =>
            {
                string verb = (body ?? "").Trim();
                if (verb == "clear") { WrathAccess.Events.EventHistory.Clear(); return "cleared" + System.Environment.NewLine; }
                if (verb.StartsWith("tree")) // tree:<n> = the newest n with everything under them
                {
                    int deep;
                    return WrathAccess.Events.EventHistory.Dump(int.TryParse(verb.Substring(4).TrimStart(':'), out deep) ? deep : 5, true);
                }
                if (verb == "state")
                {
                    var sys = WrathAccess.Exploration.Overlays.EventsSystem.Current;
                    return "state=" + WrathAccess.Events.EventSettings.States[WrathAccess.Events.EventSettings.CurrentState()]
                        + " system=" + (sys == null ? "none" : sys.On ? "on" : "off")
                        + " tree=" + (sys?.Tree?.FullPath ?? "none")
                        + " exploring=" + WrathAccess.Exploration.Overlays.OverlayManager.Exploring + System.Environment.NewLine;
                }
                if (verb == "presets") return PresetCheck.Run(WrathAccess.Settings.ModSettings.GetCategory("defaults.events"));
                if (verb.StartsWith("sim:")) return EventSim.Run(verb.Substring(4)) + System.Environment.NewLine;
                if (verb.StartsWith("raise:"))
                {
                    var rest = verb.Substring(6);
                    int colon = rest.IndexOf(':');
                    if (colon <= 0) return "usage: raise:<type id>:<text>" + System.Environment.NewLine;
                    var type = WrathAccess.Events.EventTypes.Get(rest.Substring(0, colon));
                    if (type == null) return "no such event type" + System.Environment.NewLine;
                    WrathAccess.Events.EventDispatcher.Raise(new WrathAccess.Events.TextEvent(type, rest.Substring(colon + 1)));
                    return "raised" + System.Environment.NewLine;
                }
                int n;
                if (!int.TryParse(verb, out n)) n = 40;
                return WrathAccess.Events.EventHistory.Dump(n);
            }));
        }

        private static string RefreshAssets()
        {
            WrathAccess.Localization.LocalizationManager.Initialize();
            WrathAccess.Exploration.EnvDescriptions.ReloadAssets(); // _assets.json is otherwise load-once
            WrathAccess.Exploration.EnvDescriptions.Refresh(null);
            WrathAccess.Exploration.AreaDetails.Refresh(null);
            WrathAccess.Exploration.Composites.Refresh(null);
            WrathAccess.Exploration.ObjectNames.Refresh(null);
            WrathAccess.Exploration.SlabPuzzle.Reload();
            WrathAccess.Exploration.RoomMap.InvalidateSoon(); // curated walls/merges live in the same file
            return "assets refreshed: locale + descriptions (room map rebuilding)\n";
        }

        public static void Unregister()
        {
            var s = DevServer.Instance;
            WrathAccess.Speech.SpeechManager.Observer = null;
            s.UnregisterRoute("/gui");
            s.UnregisterRoute("/input");
            s.UnregisterRoute("/loadsave");
            s.UnregisterRoute("/assets");
            s.UnregisterRoute("/imgui");
            s.UnregisterRoute("/trace");
            s.UnregisterRoute("/events");
            EventTracer.Stop(); // drops its event-bus subscription and writes what it has
        }

        // Fire one of our InputActions by key, exactly as InputManager.Tick routes a real press: a UI action
        // goes to the navigator; anything else fires its handler. Lets the dev driver drive nav (ui.down,
        // ui.activate, ui.next…) and global hotkeys. Unknown key → list what's available. Main-thread only.
        private static string Inject(string key)
        {
            foreach (var a in InputManager.Actions)
            {
                if (a.Key != key) continue;
                bool consumed = a.Category == InputCategory.UI && Navigation.DispatchJustPressed(a);
                if (!consumed) a.InvokePerformed();
                return "fired " + key + (consumed ? " (navigator)" : " (handler)") + "\n";
            }
            var sb = new StringBuilder("[unknown action] " + key + "\navailable:\n");
            foreach (var a in InputManager.Actions) sb.Append("  ").Append(a.Key).Append('\n');
            return sb.ToString();
        }

        // Load a save from the main menu and BLOCK until the gameplay scene is interactive, so the driver
        // can script "drop me in-game" in one call. body = "latest" (default) | "quick" | "area:<Blueprint>"
        // | an index into the save list. Drives the CONTINUE-button path, then polls for a play context.
        private static string LoadSave(string body)
        {
            var srv = DevServer.Instance;
            string sel = (body ?? "").Trim();
            if (sel.Length == 0) sel = "latest";

            string kick = srv.OnMain(() =>
            {
                var game = Kingmaker.Game.Instance;
                if (game == null || game.SaveManager == null) return "[not ready] no SaveManager yet; retry\n";
                var lp = Kingmaker.EntitySystem.Persistence.LoadingProcess.Instance;
                if (lp == null || lp.IsLoadingScreenActive) return "[not ready] still on a loading screen; retry\n";
                var mm = game.UI?.MainMenu;
                if (mm == null) return "[not ready] not at the main menu (load only from the title screen); retry\n";
                var save = ResolveSave(game.SaveManager, sel);
                if (save == null) return "[no save] '" + sel + "' not found (saves still loading? retry)\n";
                // The real Continue-button path: MainMenu.LoadGame wraps the load in EnterGame (loading
                // screen, menu teardown, obligatory scenes) — calling LoadGameFromMainMenu directly
                // leaves a broken half-load.
                mm.LoadGame(save);
                return "ok\n";
            });
            if (kick != "ok\n") return kick;

            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (timer.Elapsed.TotalSeconds < 90)
            {
                string status = srv.OnMain(() =>
                {
                    var lp = Kingmaker.EntitySystem.Persistence.LoadingProcess.Instance;
                    if (lp != null && lp.IsLoadingScreenActive) return "";
                    string key = WrathAccess.Screens.ScreenManager.Current?.Key;
                    bool inPlay = key == "ctx.ingame" || key == "ctx.tacticalcombat" || key == "ctx.globalmap";
                    return inPlay ? "loaded '" + sel + "': screen=" + key + "\n" : "";
                });
                if (status.Length > 0) return status;
                Thread.Sleep(150);
            }
            return "[timeout] load '" + sel + "' did not become interactive within 90s\n";
        }

        private static Kingmaker.EntitySystem.Persistence.SaveInfo ResolveSave(
            Kingmaker.EntitySystem.Persistence.SaveManager mgr, string sel)
        {
            if (sel == "latest") return mgr.GetLatestSave();
            if (sel == "quick") return mgr.GetNewestQuickslot();
            // "area:<BlueprintName>" = the newest save made IN that area (story-correct etude state).
            if (sel.StartsWith("area:", StringComparison.OrdinalIgnoreCase))
            {
                string area = sel.Substring("area:".Length).Trim();
                Kingmaker.EntitySystem.Persistence.SaveInfo best = null;
                foreach (var s in mgr)
                    if (s != null && s.Area != null && s.Area.name == area
                        && (best == null || s.SystemSaveTime > best.SystemSaveTime))
                        best = s;
                return best;
            }
            if (int.TryParse(sel, out int idx))
            {
                int i = 0;
                foreach (var s in mgr) if (i++ == idx) return s;
                return null;
            }
            return mgr.GetLatestSave();
        }
    }
}
#endif
