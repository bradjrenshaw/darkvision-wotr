using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;                     // ConditionalWeakTable
using HarmonyLib;
using Kingmaker.Blueprints;                               // BlueprintFaction
using Kingmaker.ElementsSystem;                           // ContextData
using Kingmaker.EntitySystem;                             // EntityDataBase
using Kingmaker.EntitySystem.Entities;                    // UnitEntityData
using Kingmaker.Localization;                             // LocalizedString
using Kingmaker.UI;                                       // UIAccess
using Kingmaker.UI.Models.Log;                            // GameLogDisabled
using Kingmaker.UI.Models.Log.CombatLog_ThreadSystem;     // LogThreadBase, CombatLogMessage
using Kingmaker.UI.Models.Log.CombatLog_ThreadSystem.LogThreads.LifeEvents; // ItemsCollectionLogThread
using Kingmaker.UI.Models.Log.CombatLog_ThreadSystem.LogThreads.Combat; // RollSkillCheckLogThread
using Kingmaker.UI.MVVM._VM.Tooltip.Templates;             // TooltipTemplateSimple
using Kingmaker.UI.Models.Log.Events;                     // GameLogEvent
using Kingmaker.UnitLogic;                                // UnitDescriptor
using Kingmaker.Visual.Sound;                             // UnitAsksComponent
using UnityEngine;

namespace WrathAccess.Events
{
    /// <summary>
    /// The game's log as a SOURCE of events. Every one of the game's ~60 log threads adds its lines
    /// through <c>LogThreadBase.AddMessage</c>, so one Harmony postfix sees them all (nothing to
    /// resubscribe when the per-session thread service is rebuilt on load). Each line becomes a
    /// <see cref="TextEvent"/> of the type that belongs to its thread.
    /// </summary>
    [HarmonyPatch(typeof(LogThreadBase), "AddMessage")]
    internal static class LogSource
    {
        private static void Postfix(LogThreadBase __instance, CombatLogMessage newMessage)
        {
            try
            {
                // The game's own gate: under this flag the line is not added to the log at all.
                if ((bool)ContextData<GameLogDisabled>.Current) return;
                string text = newMessage?.Message;
                if (string.IsNullOrWhiteSpace(text)) return;
                if (WornGear.Moving) return;
                if (__instance is RollSkillCheckLogThread) { CheckSource.Explain(newMessage); return; }
                var type = EventTypes.ForThread(__instance.GetType().Name);
                if (type == null) return;
                CheckSource.Flush(); // what came of a check follows the check
                text = TextUtil.StripRichText(text);
                if (string.IsNullOrWhiteSpace(text)) return;
                EventDispatcher.Raise(WithTooltip(new TextEvent(type, text, type.MayBeVoiced && VoicedLines.Matches(text)), newMessage, text));
            }
            catch (Exception e) { Main.Log?.Error("[events] log line: " + e.Message); }
        }

        // What the line shows on hover: a breakdown, or what it is about (an item, a spell). Most lines
        // only repeat themselves there.
        private static TextEvent WithTooltip(TextEvent e, CombatLogMessage line, string text)
        {
            if (line.Tooltip is TooltipTemplateSimple simple)
            {
                string said = TextUtil.StripRichText(simple.Description);
                if (!string.IsNullOrWhiteSpace(said) && said != text) e.Explain(() => line);
            }
            else if (line.Tooltip != null) e.Tooltip = () => line.Tooltip;
            return e;
        }
    }

    /// <summary>
    /// A creature that changes sides for a while (dominated, charmed, confused) takes its worn gear with
    /// it: the game moves each piece from the party's shared inventory to one of the creature's own, and
    /// back again afterwards. Its log calls that nine items lost, then nine gained, when nothing left
    /// anyone's hands, so those lines are not ours to speak. Lasting changes of side keep theirs: a
    /// companion who leaves for good does take the gear.
    /// </summary>
    internal static class WornGear
    {
        private static int _switching;
        private static readonly ConditionalWeakTable<GameLogEvent, object> _moves = new ConditionalWeakTable<GameLogEvent, object>();

        /// <summary>The log is printing one of those moves right now.</summary>
        public static bool Moving { get; private set; }

        [HarmonyPatch(typeof(UnitDescriptor), "SwitchFactions", new[] { typeof(BlueprintFaction), typeof(bool), typeof(bool) })]
        private static class Switching
        {
            private static void Prefix(bool permanently, out bool __state)
            {
                __state = !permanently;
                if (__state) _switching++;
            }
            private static void Finalizer(bool __state) { if (__state) _switching--; }
        }

        // The log prints from a queue, a few entries a frame, so the moves are marked as they are queued.
        [HarmonyPatch(typeof(GameLogController.GameEventsHandler), "AddEvent")]
        private static class Queued
        {
            private static void Prefix(GameLogEvent __0)
            {
                if (_switching > 0 && __0 is GameLogEventItemsCollection) _moves.GetOrCreateValue(__0);
            }
        }

        [HarmonyPatch(typeof(ItemsCollectionLogThread), "HandleEvent")]
        private static class Printed
        {
            private static void Prefix(GameLogEventItemsCollection __0) => Moving = __0 != null && _moves.TryGetValue(__0, out _);
            private static void Finalizer() => Moving = false;
        }
    }

    /// <summary>
    /// Knows which recent lines the game is playing ALOUD, so the "read voiced lines" setting can skip
    /// them. A bark reaches the log as text only, a few frames after it was shown (the log is
    /// throttled), so the two places that start a voice note the text here and the log line is matched
    /// against the notes: a bark shown from a localized string that has a voice-over, and a unit's
    /// "ask" (a combat shout from its voice set) that posted a sound.
    /// </summary>
    internal static class VoicedLines
    {
        private struct Note { public string Text; public float Time; }
        private static readonly List<Note> _recent = new List<Note>();
        private const float Lifetime = 8f; // seconds, real time
        private static MethodInfo _actualKey;

        public static void Install(Harmony harmony)
        {
            _recent.Clear();
            _actualKey = AccessTools.Method(typeof(LocalizedString), "GetActualKey");
            Patch(harmony, AccessTools.Method(typeof(UIAccess), "Bark",
                new[] { typeof(EntityDataBase), typeof(LocalizedString), typeof(float), typeof(bool) }), nameof(BarkPrefix), "UIAccess.Bark");
            Patch(harmony, AccessTools.Method(typeof(UIAccess), "BarkSubtitle",
                new[] { typeof(UnitEntityData), typeof(LocalizedString), typeof(float), typeof(bool) }), nameof(BarkPrefix), "UIAccess.BarkSubtitle");
            Patch(harmony, AccessTools.Method(typeof(UnitAsksComponent.Bark), "Play",
                new[] { typeof(UnitAsksComponent.BarkEntry) }), nameof(AskPrefix), "UnitAsksComponent.Bark.Play");
        }

        private static void Patch(Harmony harmony, MethodBase target, string prefix, string name)
        {
            try
            {
                if (target == null) { Main.Log?.Warning("[events] voiced lines: " + name + " not found"); return; }
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(VoicedLines), prefix));
            }
            catch (Exception e) { Main.Log?.Warning("[events] voiced lines: " + name + ": " + e.Message); }
        }

        private static void BarkPrefix(LocalizedString text)
        {
            try { if (HasVoiceOver(text)) Add(text); } catch { }
        }

        private static void AskPrefix(UnitAsksComponent.BarkEntry entry)
        {
            try
            {
                if (entry == null || string.IsNullOrEmpty(entry.AkEvent) || entry.Text == null) return;
                Add(entry.Text.String);
            }
            catch { }
        }

        // The same test the game makes before playing a line: is there an entry for it in the sound pack?
        private static bool HasVoiceOver(LocalizedString text)
        {
            if (text == null || _actualKey == null) return false;
            var pack = Kingmaker.Localization.LocalizationManager.SoundPack;
            if (pack == null) return false;
            var key = _actualKey.Invoke(text, null) as string;
            return !string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(pack.GetText(key, false));
        }

        private static void Add(string text)
        {
            text = TextUtil.StripRichText(text ?? "");
            if (string.IsNullOrWhiteSpace(text)) return;
            _recent.Add(new Note { Text = text.Trim(), Time = Time.realtimeSinceStartup });
        }

        /// <summary>Is this log line (speaker plus text) one the game has just started speaking aloud?</summary>
        public static bool Matches(string line)
        {
            if (_recent.Count == 0 || string.IsNullOrEmpty(line)) return false;
            float now = Time.realtimeSinceStartup;
            _recent.RemoveAll(n => now - n.Time > Lifetime);
            foreach (var n in _recent)
                if (line.IndexOf(n.Text, StringComparison.Ordinal) >= 0) return true;
            return false;
        }
    }
}
