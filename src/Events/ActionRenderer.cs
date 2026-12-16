using System;
using System.Collections.Generic;
using Kingmaker.EntitySystem.Entities;
using WrathAccess.Events.Grouping;

namespace WrathAccess.Events
{
    /// <summary>How much of an action is spoken (docs/design/events-system.md, 4.5).</summary>
    internal enum EventDetail { Minimal, Summary, Detailed, Full }

    /// <summary>
    /// Turns one finished action into its spoken line, from localized templates. It looks at facts
    /// only, never at the game. Two families:
    ///
    /// - An ATTACK: one attacker, one target, one or more attempts ("Seelah hits Ghoul 2 of 3 times
    ///   for 17 damage, 1 critical hit"; "Ghoul misses Seelah").
    /// - An EFFECT: something with a name (a spell, a cloud, a burning condition), possibly a
    ///   caster, and what it did to one or more creatures ("Nenio's Burning Hands: 3 enemies, 27
    ///   damage, 1 dead; 2 saved"; "Ember's Blindness: Ghoul gains Blinded"). With no name it is the
    ///   plain "Ghoul takes 5 damage".
    ///
    /// A line is about the creatures of ONE bucket (party, enemy or neutral): a Fireball that also
    /// catches a companion is two lines, each in its own voice.
    /// </summary>
    internal static class ActionRenderer
    {
        // Something a creature got: the verb picks the template ("gain", "take", "recover").
        private struct Part
        {
            public string Verb, What;
            public bool Is(Part o) => Verb == o.Verb && What == o.What;
        }

        // Everything the action did to one creature.
        private sealed class Row
        {
            public UnitEntityData Unit;
            public int Amount, Hits, Misses, Criticals, Sneaks;
            public bool NoAmount = true; // every hit was one that deals no damage by nature
            public int Healed;
            public readonly List<Part> Parts = new List<Part>();
            public bool Resisted, Evaded, Immune;
            public string ImmuneTo;
            public bool? Saved;
            public string Save; // which saving throw
            public readonly List<EffectFact> Maneuvers = new List<EffectFact>();
            public readonly List<string> Rolls = new List<string>(); // the full level
            public LifeOutcome Outcome;

            public int Attempts => Hits + Misses;
            public bool Unharmed => Resisted || Evaded || Immune || Saved == true;
            /// <summary>Nothing to say but how it avoided (or failed to avoid) the effect.</summary>
            public bool Bare => Hits == 0 && Misses == 0 && Healed == 0 && Parts.Count == 0 && Maneuvers.Count == 0;
        }

        public static string Render(ActionKind kind, bool afterEach, List<ActionFact> facts, List<LifeFact> lives,
            EventDetail detail, string bucket)
        {
            if (facts == null || facts.Count == 0) return null;

            // One row per creature, in the order they were first affected.
            var rows = new List<Row>();
            foreach (var f in facts)
            {
                // Beating spell resistance is only a roll; the effect itself shows that it worked.
                if (detail != EventDetail.Full && f is EffectFact p && p.Kind == EffectKind.Penetrated) continue;
                Row row = null;
                foreach (var r in rows) if (ReferenceEquals(r.Unit, f.Target)) { row = r; break; }
                if (row == null) rows.Add(row = new Row { Unit = f.Target });
                if (f is DamageFact damage) Add(row, damage);
                else if (f is EffectFact effect) Add(row, effect);
            }
            if (rows.Count == 0) return null;
            if (lives != null)
                foreach (var life in lives)
                    foreach (var r in rows)
                        if (ReferenceEquals(r.Unit, life.Unit)) { r.Outcome = life.Outcome; break; }

            if ((kind == ActionKind.Swing || kind == ActionKind.FullAttack) && rows.Count == 1)
            {
                var blows = new List<DamageFact>();
                var caused = new List<EffectFact>();
                foreach (var f in facts)
                    if (f is DamageFact d) blows.Add(d);
                    else if (f is EffectFact e) caused.Add(e);
                if (blows.Count > 0 && blows[0].Actor != null)
                {
                    // The rolls of the blows; what they caused shows its own.
                    rows[0].Rolls.Clear();
                    foreach (var d in blows) Roll(rows[0], "event.roll.attack", d);
                    string line = Attacks(afterEach, blows, rows[0], detail);
                    return line == null || afterEach ? line : line + Caused(caused, rows[0], detail);
                }
            }
            return Effect(facts[0], facts, rows, detail, bucket);
        }

        // ---- the history ----

        /// <summary>One thing an action did to one creature, for the history: "8 damage with Longbow,
        /// critical hit, attack roll 22 against 12", "Will failed, 9 against 19", "gains Blinded".</summary>
        public static string Step(ActionFact f, bool rolls)
        {
            var row = new Row { Unit = f.Target };
            string line;
            if (f is DamageFact d)
            {
                Add(row, d);
                line = d.Missed ? Loc.T("event.attack.item.miss") : d.NoAmount ? Loc.T("history.hit")
                     : Loc.T(d.Amount <= 0 ? "event.damage.none.and" : "event.damage.and", new { amount = d.Amount });
                if (!string.IsNullOrEmpty(d.Weapon)) line = Loc.T("event.attack.weapon", new { line, weapon = d.Weapon });
                line = Tags(line, row.Criticals, row.Sneaks, false);
                if (d.Missed) line = Why(line, d, EventDetail.Detailed);
                return rolls ? Rolls(line, row) : line;
            }
            var e = (EffectFact)f;
            Add(row, e);
            switch (e.Kind)
            {
                case EffectKind.Healed: line = Loc.T("event.heal.and", new { amount = e.Amount }); break;
                case EffectKind.Saved: line = Loc.T("event.caused.saved", new { save = e.What }); break;
                case EffectKind.FailedSave: line = Loc.T("event.caused.failed", new { save = e.What }); break;
                case EffectKind.Maneuver: case EffectKind.FailedManeuver:
                    return Outcome(e, Loc.T(e.Kind == EffectKind.Maneuver ? "event.caused.saved" : "event.caused.failed", new { save = e.What }),
                        rolls ? EventDetail.Full : EventDetail.Detailed);
                case EffectKind.Immune: line = Loc.T(e.What != null ? "event.fare.immune_to.and" : "event.fare.immune.and", new { what = e.What }); break;
                case EffectKind.Resisted: line = Loc.T("history.resisted"); break;
                case EffectKind.Penetrated: line = Loc.T("history.penetrated"); break;
                case EffectKind.Evaded: line = Loc.T("event.fare.evaded.and"); break;
                default: line = Loc.T("event.part." + row.Parts[0].Verb + ".and", new { what = row.Parts[0].What }); break;
            }
            return rolls && e.Rolled.HasValue ? Loc.T("event.check.roll", new { line, roll = e.Rolled.Value, against = e.Against }) : line;
        }

        /// <summary>All that became of one creature of several: "Seelah: Reflex failed, 18 damage, dead".</summary>
        public static string Creature(List<ActionFact> facts, IReadOnlyList<ModEvent> lives)
        {
            var row = new Row { Unit = facts[0].Target };
            var items = new List<string>();
            foreach (var f in facts) items.Add(Step(f, false));
            foreach (var l in lives)
                if (l is LifeFact life && ReferenceEquals(life.Unit, row.Unit)) row.Outcome = life.Outcome;
            return Fate(Loc.T("event.detail.list", new { line = row.Unit?.CharacterName, items = string.Join(", ", items.ToArray()) }), row);
        }

        private static void Add(Row row, DamageFact f)
        {
            Roll(row, "event.roll.attack", f);
            if (f.Missed) { row.Misses++; return; }
            row.Amount += f.Amount;
            row.Hits++;
            if (f.Critical) row.Criticals++;
            if (f.Sneak) row.Sneaks++;
            if (!f.NoAmount) row.NoAmount = false;
        }

        private static void Add(Row row, EffectFact f)
        {
            switch (f.Kind)
            {
                case EffectKind.Healed: row.Healed += f.Amount; break;
                case EffectKind.StatDamage: AddPart(row, "take", "event.what.stat_damage", f); break;
                case EffectKind.StatDrain: AddPart(row, "take", "event.what.stat_drain", f); break;
                case EffectKind.StatDamageHealed: AddPart(row, "recover", "event.what.stat_damage", f); break;
                case EffectKind.StatDrainHealed: AddPart(row, "recover", "event.what.stat_drain", f); break;
                case EffectKind.EnergyDrain: AddPart(row, "take", f.Amount == 1 ? "event.what.level" : "event.what.levels", f); break;
                case EffectKind.EnergyHealed: AddPart(row, "recover", f.Amount == 1 ? "event.what.level" : "event.what.levels", f); break;
                case EffectKind.Gained:
                {
                    var gained = new Part { Verb = "gain", What = f.What };
                    foreach (var p in row.Parts) if (p.Is(gained)) return;
                    row.Parts.Add(gained);
                    break;
                }
                case EffectKind.Immune: row.Immune = true; if (f.What != null) row.ImmuneTo = f.What; break;
                case EffectKind.Resisted: row.Resisted = true; Roll(row, "event.roll.resistance", f); break;
                case EffectKind.Penetrated: Roll(row, "event.roll.resistance", f); break;
                case EffectKind.Saved:
                case EffectKind.FailedSave:
                    // A spell can ask twice (and any failure counts); the last roll decides.
                    row.Saved = f.Kind == EffectKind.Saved;
                    row.Save = f.What;
                    Roll(row, "event.roll.save", f);
                    break;
                case EffectKind.Evaded: row.Evaded = true; break;
                case EffectKind.Maneuver: case EffectKind.FailedManeuver: row.Maneuvers.Add(f); break;
            }
        }

        private static void AddPart(Row row, string verb, string key, EffectFact f)
            => row.Parts.Add(new Part { Verb = verb, What = Loc.T(key, new { count = f.Amount, stat = f.What }) });

        private static void Roll(Row row, string key, ActionFact f)
        {
            if (f.Rolled.HasValue)
                row.Rolls.Add(Loc.T(key, new { save = (f as EffectFact)?.What, roll = f.Rolled.Value, against = f.Against }));
        }

        // ---- attacks ----

        private static string Attacks(bool afterEach, List<DamageFact> facts, Row row, EventDetail detail)
        {
            var first = facts[0];
            if (afterEach)
            {
                // Each attack was already spoken: a total is only worth a line for several.
                if (row.Attempts < 2 || row.Hits == 0) return null;
                return Loc.T(row.Misses > 0 ? "event.attack.total.some" : "event.attack.total", Args(first.Actor, row));
            }
            string line = row.Hits == 0 ? Miss(facts, row, detail) : Attack(first.Actor, row, facts, detail);
            line = Fate(line, row);
            return first.Opportunity ? Loc.T("event.attack.opportunity", new { line }) : line;
        }

        // A maneuver's line with why it came to nothing, and the roll at the full level.
        private static string Outcome(EffectFact maneuver, string line, EventDetail detail)
        {
            if (!string.IsNullOrEmpty(maneuver.Reason)) return Loc.T("event.miss.reason", new { line, reason = maneuver.Reason });
            return detail == EventDetail.Full && maneuver.Rolled.HasValue
                ? Loc.T("event.check.roll", new { line, roll = maneuver.Rolled.Value, against = maneuver.Against }) : line;
        }

        // What the blows did to their target besides damage: "; Reflex failed; gains Staggered".
        private static string Caused(List<EffectFact> facts, Row row, EventDetail detail)
        {
            // To the dead it makes no difference.
            if (facts.Count == 0 || row.Outcome == LifeOutcome.Died) return "";
            var pieces = new List<string>();
            void Say(string piece) { if (!pieces.Contains(piece)) pieces.Add(piece); } // once, however many blows

            foreach (var f in row.Maneuvers)
                Say(Outcome(f, Loc.T(f.Kind == EffectKind.Maneuver ? "event.caused.saved" : "event.caused.failed", new { save = f.What }), detail));
            foreach (var f in facts)
            {
                if (f.Kind != EffectKind.Saved && f.Kind != EffectKind.FailedSave) continue;
                // In the shortest form a failed save is only told by what came of it.
                if (detail == EventDetail.Minimal && f.Kind == EffectKind.FailedSave && row.Parts.Count > 0) continue;
                string save = Loc.T(f.Kind == EffectKind.Saved ? "event.caused.saved" : "event.caused.failed", new { save = f.What });
                Say(detail == EventDetail.Full && f.Rolled.HasValue
                    ? Loc.T("event.check.roll", new { line = save, roll = f.Rolled.Value, against = f.Against }) : save);
            }
            if (row.Immune) Say(Loc.T(row.ImmuneTo != null ? "event.fare.immune_to.and" : "event.fare.immune.and", new { what = row.ImmuneTo }));
            if (row.Resisted) Say(Loc.T("event.fare.resisted.and"));
            if (row.Evaded) Say(Loc.T("event.fare.evaded.and"));
            if (row.Healed > 0) Say(Loc.T("event.heal.and", new { amount = row.Healed }));
            foreach (var verb in Verbs)
            {
                string what = Whats(row, verb);
                if (what != null) Say(Loc.T("event.part." + verb + ".and", new { what }));
            }
            return pieces.Count == 0 ? "" : "; " + string.Join("; ", pieces.ToArray());
        }

        private static object Args(UnitEntityData attacker, Row row)
            => new { attacker = attacker.CharacterName, target = row.Unit?.CharacterName, count = row.Hits, attempts = row.Attempts, amount = row.Amount };

        private static string Attack(UnitEntityData attacker, Row row, List<DamageFact> facts, EventDetail detail)
        {
            string key = row.Misses > 0 ? "event.attack.some" : row.Hits == 1 ? "event.attack.hit" : "event.attack.hits";
            string form = row.NoAmount ? ".bare" : row.Amount <= 0 ? ".none" : detail == EventDetail.Minimal ? ".minimal" : "";
            string line = Loc.T(key + form, Args(attacker, row));
            if (detail >= EventDetail.Detailed) line = With(line, facts);
            line = Tags(line, row.Criticals, row.Sneaks, row.Attempts > 1);
            return Blows(line, row, facts, detail);
        }

        private static string Miss(List<DamageFact> facts, Row row, EventDetail detail)
        {
            var first = facts[0];
            string line;
            if (row.Misses > 1)
            {
                line = Loc.T("event.attack.misses", new { attacker = first.Actor.CharacterName, target = row.Unit?.CharacterName, count = row.Misses });
                return detail == EventDetail.Full ? Blows(line, row, facts, detail) : line;
            }
            line = Loc.T("event.attack.miss", new { attacker = first.Actor.CharacterName, target = row.Unit?.CharacterName });
            if (detail >= EventDetail.Detailed) line = With(line, facts);
            return Blows(Why(line, first, detail), row, facts, detail);
        }

        // Each blow of several at the detailed level; the rolls too, at the full one.
        private static string Blows(string line, Row row, List<DamageFact> facts, EventDetail detail)
        {
            if (detail < EventDetail.Detailed) return line;
            if (facts.Count < 2) return detail == EventDetail.Full ? Rolls(line, row) : line;
            var each = new List<string>();
            foreach (var f in facts)
            {
                string item = f.Missed ? Loc.T("event.attack.item.miss") : f.Amount.ToString();
                if (detail == EventDetail.Full && f.Rolled.HasValue)
                    item = Loc.T("event.attack.item.roll", new { item, roll = f.Rolled.Value, against = f.Against });
                each.Add(item);
            }
            return Loc.T("event.detail.list", new { line, items = string.Join(", ", each.ToArray()) });
        }

        private static string Rolls(string line, Row row)
            => row.Rolls.Count == 0 ? line : line + ", " + string.Join(", ", row.Rolls.ToArray());

        private static string Why(string line, DamageFact miss, EventDetail detail)
            => !string.IsNullOrEmpty(miss.Reason) && (miss.NotableReason || detail >= EventDetail.Detailed)
                ? Loc.T("event.miss.reason", new { line, reason = miss.Reason }) : line;

        // What the attacks were made with, when it was one thing (claws and a bite are several).
        private static string With(string line, List<DamageFact> facts)
        {
            string weapon = facts[0].Weapon;
            if (string.IsNullOrEmpty(weapon)) return line;
            foreach (var f in facts) if (f.Weapon != weapon) return line;
            return Loc.T("event.attack.weapon", new { line, weapon });
        }

        // Critical hits and sneak attacks, counted when the line is about several attacks.
        private static string Tags(string line, int criticals, int sneaks, bool counted)
        {
            if (criticals > 0)
                line = Loc.T("event.tag.critical" + (!counted ? "" : criticals == 1 ? ".one" : ".many"), new { line, count = criticals });
            if (sneaks > 0)
                line = Loc.T("event.tag.sneak" + (!counted ? "" : sneaks == 1 ? ".one" : ".many"), new { line, count = sneaks });
            return line;
        }

        // ---- spells, abilities and lasting effects ----

        private static string Effect(ActionFact first, List<ActionFact> facts, List<Row> rows, EventDetail detail, string bucket)
        {
            string label = first.Label, caster = first.Actor?.CharacterName;
            bool named = caster != null && detail != EventDetail.Minimal;

            if (rows.Count == 1 && rows[0].Maneuvers.Count > 0) return Maneuver(rows[0], label, detail);
            if (rows.Count == 1 && label != null && detail != EventDetail.Minimal && ToldBySave(rows[0], detail))
                return Against(rows[0], caster, label, detail);

            // The whole of it is a condition named like the spell: "Ember's Guidance on Seelah", not
            // "Ember's Guidance: Seelah gains Guidance".
            bool spellItself = label != null;
            foreach (var r in rows)
                spellItself &= r.Hits == 0 && r.Misses == 0 && r.Healed == 0 && r.Maneuvers.Count == 0 && !r.Unharmed && r.Outcome == LifeOutcome.None
                    && r.Parts.Count == 1 && r.Parts[0].Verb == "gain" && r.Parts[0].What == label;
            if (spellItself)
            {
                string on = rows.Count == 1 || detail == EventDetail.Detailed ? Names(rows, r => true) : Who(bucket, rows.Count);
                string line = Loc.T(named ? "event.effect.on.caster" : "event.effect.on", new { caster, label, name = on });
                if (detail < EventDetail.Full) return line;
                if (rows.Count == 1) return Rolls(line, rows[0]);
                var names = new List<string>();
                foreach (var r in rows) names.Add(Rolls(r.Unit?.CharacterName, r));
                return Loc.T("event.detail.list", new { line, items = string.Join("; ", names.ToArray()) });
            }

            // It missed the only creature it was aimed at: there is no "what it did" to label.
            if (label != null && rows.Count == 1 && rows[0].Misses > 0 && rows[0].Hits == 0 && rows[0].Healed == 0
                && rows[0].Parts.Count == 0 && first is DamageFact miss)
            {
                string line = Loc.T(named ? "event.effect.miss.caster" : "event.effect.miss",
                    new { caster, label, name = rows[0].Unit?.CharacterName });
                line = Why(line, miss, detail);
                return detail == EventDetail.Full ? Rolls(line, rows[0]) : line;
            }

            string body = rows.Count == 1 ? One(rows[0], label != null, detail)
                : detail == EventDetail.Detailed ? ByName(rows) : Many(rows, detail, bucket);
            if (string.IsNullOrEmpty(body) || label == null) return body;
            return Loc.T(named ? "event.effect.labelled.caster" : "event.effect.labelled", new { caster, label, body });
        }

        // One creature that rolled a save: the save comes first, what followed from it after. (A failed
        // one is left to show in its consequences below the detailed level.)
        private static bool ToldBySave(Row row, EventDetail detail)
            => row.Saved.HasValue && row.Save != null && !row.Immune && !row.Resisted && !row.Evaded
                && (row.Saved.Value || row.Bare || detail >= EventDetail.Detailed);

        // "Seelah: fails Will save against Succubus's Dominate Person, gains Domination".
        private static string Against(Row row, string caster, string label, EventDetail detail)
        {
            string source = caster != null ? Loc.T("event.save.source", new { caster, label }) : label;
            var parts = new List<string>
            {
                Loc.T(row.Saved.Value ? "event.save.passed" : "event.save.failed", new { name = row.Unit?.CharacterName, save = row.Save, source }),
            };
            return Consequences(parts, row, label, !row.Saved.Value, detail);
        }

        // A combat maneuver against one creature: "Magical Trevor: Trip against Succubus failed".
        private static string Maneuver(Row row, string label, EventDetail detail)
        {
            var parts = new List<string>();
            foreach (var f in row.Maneuvers)
                parts.Add(Outcome(f, Loc.T(f.Kind == EffectKind.Maneuver ? "event.maneuver.passed" : "event.maneuver.failed",
                    new { name = f.Actor?.CharacterName, maneuver = f.What, target = row.Unit?.CharacterName }), detail));
            if (row.Saved.HasValue) parts.Add(Loc.T(row.Saved.Value ? "event.fare.saved.and" : "event.fare.failed.and"));
            return Consequences(parts, row, label, true, detail);
        }

        // What followed, when the line has already said what happened first.
        private static string Consequences(List<string> parts, Row row, string label, bool took, EventDetail detail)
        {
            if (row.Hits > 0)
                parts.Add(Tags(Loc.T(row.Amount <= 0 ? "event.damage.none.and" : "event.damage.and", new { amount = row.Amount }),
                    row.Criticals, row.Sneaks, row.Attempts > 1));
            if (row.Misses > 0) parts.Add(Loc.T("event.count.missed", new { count = row.Misses }));
            if (row.Healed > 0) parts.Add(Loc.T("event.heal.and", new { amount = row.Healed }));
            // A condition named like the spell goes without saying.
            row.Parts.RemoveAll(p => p.Verb == "gain" && p.What == label && took);
            foreach (var verb in Verbs)
            {
                string what = Whats(row, verb);
                if (what != null) parts.Add(Loc.T("event.part." + verb + ".and", new { what }));
            }
            if (detail == EventDetail.Full) parts.AddRange(row.Rolls);
            return Fate(string.Join(", ", parts.ToArray()), row);
        }

        // One creature: what it took or got, how it fared against it, what became of it.
        private static string One(Row row, bool labelled, EventDetail detail)
        {
            string name = row.Unit?.CharacterName;
            var parts = new List<string>();
            if (row.Hits > 0)
            {
                var args = new { name, amount = row.Amount };
                string took = row.Amount <= 0 ? Loc.T("event.damage.none", args)
                    : detail != EventDetail.Minimal ? Loc.T("event.damage", args)
                    : Loc.T(labelled ? "event.damage.short" : "event.damage.minimal", args);
                parts.Add(Tags(took, row.Criticals, row.Sneaks, row.Attempts > 1));
            }
            if (row.Misses > 0) parts.Add(Loc.T("event.count.missed", new { count = row.Misses }));
            if (row.Healed > 0) parts.Add(Loc.T(parts.Count == 0 ? "event.heal" : "event.heal.and", new { name, amount = row.Healed }));
            foreach (var verb in Verbs)
            {
                string what = Whats(row, verb);
                if (what != null) parts.Add(Loc.T("event.part." + verb + (parts.Count == 0 ? ".one" : ".and"), new { name, what }));
            }

            string form = parts.Count == 0 ? ".one" : ".and";
            if (row.Immune) parts.Add(Loc.T((row.ImmuneTo != null ? "event.fare.immune_to" : "event.fare.immune") + form, new { name, what = row.ImmuneTo }));
            else if (row.Resisted) parts.Add(Loc.T("event.fare.resisted" + form, new { name }));
            else if (row.Evaded) parts.Add(Loc.T("event.fare.evaded" + form, new { name }));
            // With nothing to say what it was against, at least say which save it was.
            else if (row.Saved.HasValue && parts.Count == 0 && !labelled && row.Save != null)
                parts.Add(Loc.T(row.Saved.Value ? "event.fare.saved.which" : "event.fare.failed.which", new { name, save = row.Save }));
            else if (row.Saved == true) parts.Add(Loc.T("event.fare.saved" + form, new { name }));
            // A failed save shows in what happened; it is only news when nothing else does.
            else if (row.Saved == false && (parts.Count == 0 || detail >= EventDetail.Detailed)) parts.Add(Loc.T("event.fare.failed" + form, new { name }));
            if (detail == EventDetail.Full)
            {
                if (parts.Count == 0 && row.Rolls.Count > 0) parts.Add(name);
                parts.AddRange(row.Rolls);
            }
            if (parts.Count == 0) return null;
            return Fate(string.Join(", ", parts.ToArray()), row);
        }

        private static readonly string[] Verbs = { "take", "gain", "recover" };

        private static string Whats(Row row, string verb)
        {
            var list = new List<string>();
            foreach (var p in row.Parts) if (p.Verb == verb) list.Add(p.What);
            return list.Count == 0 ? null : string.Join(", ", list.ToArray());
        }

        // What became of the creature the line is about, which is not named again: "Ulbrig hits Schir
        // for 20 damage, dead".
        private static string Fate(string line, Row row)
            => row.Outcome == LifeOutcome.Died ? Loc.T("event.suffix.dead", new { line })
             : row.Outcome == LifeOutcome.Unconscious ? Loc.T("event.suffix.unconscious", new { line }) : line;

        private static string Who(string bucket, int count) => Loc.T("event.who." + bucket, new { count });

        // The creatures a test picks, by name; several of the same name are counted ("2 Schir").
        private static string Names(List<Row> rows, Func<Row, bool> test)
        {
            var names = new List<string>();
            var counts = new List<int>();
            foreach (var r in rows)
            {
                string name = r.Unit?.CharacterName;
                if (name == null || !test(r)) continue;
                int at = names.IndexOf(name);
                if (at >= 0) { counts[at]++; continue; }
                names.Add(name);
                counts.Add(1);
            }
            if (names.Count == 0) return null;
            for (int i = 0; i < names.Count; i++)
                if (counts[i] > 1) names[i] = Loc.T("event.who.same", new { count = counts[i], name = names[i] });
            return string.Join(", ", names.ToArray());
        }

        // Maneuvers against several creatures: each kind and outcome once, with whom it was tried on.
        private static List<string> Maneuvers(List<Row> rows, Func<List<Row>, string> who)
        {
            var pieces = new List<string>();
            var said = new HashSet<string>();
            foreach (var r in rows)
                foreach (var f in r.Maneuvers)
                {
                    if (!said.Add(f.Kind + f.What)) continue;
                    var same = rows.FindAll(o => o.Maneuvers.Exists(m => m.Kind == f.Kind && m.What == f.What));
                    pieces.Add(Loc.T(f.Kind == EffectKind.Maneuver ? "event.maneuver.many.passed" : "event.maneuver.many.failed",
                        new { maneuver = f.What, target = who(same) }));
                }
            return pieces;
        }

        // Several creatures at the detailed level: everyone by name, under what happened to them.
        // "Zova, Ulbrig 6 damage each; Seelah 12 damage; Zova, Ulbrig saved; Seelah failed".
        private static string ByName(List<Row> rows)
        {
            var pieces = new List<string>();

            // The same amount is said once, for everyone who took (or got back) that much.
            var done = new HashSet<Row>();
            foreach (var r in rows)
            {
                if (r.Hits == 0 || done.Contains(r)) continue;
                var same = rows.FindAll(o => o.Hits > 0 && o.Amount == r.Amount && o.Criticals == r.Criticals && o.Sneaks == r.Sneaks);
                done.UnionWith(same);
                string key = (r.Amount <= 0 ? "event.damage.none" : "event.damage") + (same.Count > 1 ? ".each" : "");
                pieces.Add(Tags(Loc.T(key, new { name = Names(same, o => true), amount = r.Amount }), r.Criticals, r.Sneaks, r.Attempts > 1));
            }
            done.Clear();
            foreach (var r in rows)
            {
                if (r.Healed == 0 || done.Contains(r)) continue;
                var same = rows.FindAll(o => o.Healed == r.Healed);
                done.UnionWith(same);
                pieces.Add(Loc.T(same.Count > 1 ? "event.heal.each" : "event.heal", new { name = Names(same, o => true), amount = r.Healed }));
            }
            var said = new List<Part>();
            foreach (var r in rows)
                foreach (var p in r.Parts)
                {
                    if (said.Exists(s => s.Is(p))) continue;
                    said.Add(p);
                    var same = rows.FindAll(o => o.Parts.Exists(q => q.Is(p)));
                    string names = Names(same, o => true);
                    pieces.Add(same.Count == 1 ? Loc.T("event.part." + p.Verb + ".one", new { name = names, what = p.What })
                        : Loc.T("event.part." + p.Verb + ".many", new { who = names, what = p.What }));
                }

            pieces.AddRange(Maneuvers(rows, same => Names(same, o => true)));

            void Say(string key, Func<Row, bool> test)
            {
                string names = Names(rows, test);
                if (names != null) pieces.Add(Loc.T(key, new { count = names }));
            }
            Say("event.count.dead", r => r.Outcome == LifeOutcome.Died);
            Say("event.count.unconscious", r => r.Outcome == LifeOutcome.Unconscious);
            Say("event.count.missed", r => r.Misses > 0 && r.Hits == 0);
            Say("event.count.immune", r => r.Immune);
            Say("event.count.resisted", r => !r.Immune && r.Resisted);
            Say("event.count.evaded", r => !r.Immune && !r.Resisted && r.Evaded);
            Say("event.count.saved", r => !r.Immune && !r.Resisted && !r.Evaded && r.Saved == true);
            Say("event.count.failed", r => !r.Immune && !r.Resisted && !r.Evaded && r.Saved == false);
            return pieces.Count == 0 ? null : string.Join("; ", pieces.ToArray());
        }

        // Several creatures: how many, how much, how they fared, how many went down; then each with
        // their rolls at the full level. The first thing said names the group ("3 enemies"), the rest only count.
        private static string Many(List<Row> rows, EventDetail detail, string bucket)
        {
            int hit = 0, missed = 0, healed = 0, immune = 0, resisted = 0, evaded = 0, saved = 0, failed = 0;
            int damage = 0, healing = 0, criticals = 0, sneaks = 0, dead = 0, unconscious = 0;
            Row onlyHit = null, onlyHealed = null;
            foreach (var r in rows)
            {
                if (r.Hits > 0) { hit++; onlyHit = r; }
                else if (r.Misses > 0) missed++;
                if (r.Healed > 0) { healed++; onlyHealed = r; }
                damage += r.Amount; healing += r.Healed; criticals += r.Criticals; sneaks += r.Sneaks;
                if (r.Immune) immune++;
                else if (r.Resisted) resisted++;
                else if (r.Evaded) evaded++;
                else if (r.Saved == true) saved++;
                else if (r.Saved == false && r.Bare) failed++;
                if (r.Outcome == LifeOutcome.Died) dead++;
                else if (r.Outcome == LifeOutcome.Unconscious) unconscious++;
            }

            bool minimal = detail == EventDetail.Minimal;
            var pieces = new List<string>();
            string Group(int count) => minimal || pieces.Count > 0 ? count.ToString() : Who(bucket, count);

            if (hit == 1)
            {
                // Only one was hurt: name it.
                var args = new { name = onlyHit.Unit?.CharacterName, amount = onlyHit.Amount };
                pieces.Add(onlyHit.Amount <= 0 ? Loc.T("event.damage.none", args)
                    : Loc.T(minimal ? "event.damage.short" : "event.damage", args));
            }
            else if (hit > 1)
                pieces.Add(minimal ? Loc.T("event.effect.many.minimal", new { count = hit })
                    : Loc.T("event.effect.many.damage", new { who = Who(bucket, hit), amount = damage }));
            if (healed == 1) pieces.Add(Loc.T("event.heal", new { name = onlyHealed.Unit?.CharacterName, amount = onlyHealed.Healed }));
            else if (healed > 1) pieces.Add(Loc.T("event.effect.many.healed", new { who = Group(healed), amount = healing }));

            // The same thing for several creatures is said once, with how many.
            var said = new List<Part>();
            foreach (var r in rows)
                foreach (var p in r.Parts)
                {
                    bool done = false;
                    foreach (var s in said) done |= s.Is(p);
                    if (done) continue;
                    said.Add(p);
                    int count = 0;
                    foreach (var o in rows)
                        foreach (var q in o.Parts) if (q.Is(p)) { count++; break; }
                    pieces.Add(count == 1
                        ? Loc.T("event.part." + p.Verb + ".one", new { name = r.Unit?.CharacterName, what = p.What })
                        : Loc.T("event.part." + p.Verb + ".many", new { who = Group(count), what = p.What }));
                }

            pieces.AddRange(Maneuvers(rows, same => same.Count == 1 ? same[0].Unit?.CharacterName : Who(bucket, same.Count)));

            void Count(string key, int count) { if (count > 0) pieces.Add(Loc.T(key, new { count = Group(count) })); }
            // Then, after a semicolon, how they fared: a creature can be in both halves (saved, and
            // still hurt), so the two are kept apart. "2 hit, 1 dead; 1 resisted, 1 saved".
            int effects = pieces.Count;
            Count("event.count.missed", missed);
            Count("event.count.immune", immune);
            Count("event.count.resisted", resisted);
            Count("event.count.evaded", evaded);
            Count("event.count.saved", saved);
            Count("event.count.failed", failed);
            if (pieces.Count == 0 && detail != EventDetail.Full) return null;

            string fared = effects > 0 ? string.Join(", ", pieces.GetRange(effects, pieces.Count - effects).ToArray()) : "";
            if (effects > 0) pieces.RemoveRange(effects, pieces.Count - effects);
            string line = pieces.Count > 0 ? string.Join(", ", pieces.ToArray()) : Who(bucket, rows.Count);
            line = Tags(line, criticals, sneaks, true);
            if (dead > 0) line = Loc.T("event.suffix.dead.count", new { line, count = dead });
            if (unconscious > 0) line = Loc.T("event.suffix.unconscious.count", new { line, count = unconscious });
            if (fared.Length > 0) line += "; " + fared;
            if (detail < EventDetail.Full) return line;

            var items = new List<string>();
            foreach (var r in rows) items.Add(Item(r));
            return Loc.T("event.detail.list", new { line, items = string.Join("; ", items.ToArray()) });
        }

        // One creature of several, in as few words as carry it: "Ember 9 saved", "Nenio resisted".
        private static string Item(Row r)
        {
            var words = new List<string> { r.Unit?.CharacterName };
            if (r.Hits > 0) words.Add(r.Amount.ToString());
            if (r.Healed > 0) words.Add(r.Healed.ToString());
            foreach (var p in r.Parts) words.Add(p.What);
            if (r.Misses > 0 && r.Hits == 0) words.Add(Loc.T("event.item.missed"));
            if (r.Immune) words.Add(Loc.T("event.item.immune"));
            else if (r.Resisted) words.Add(Loc.T("event.item.resisted"));
            else if (r.Evaded) words.Add(Loc.T("event.item.evaded"));
            else if (r.Saved.HasValue) words.Add(Loc.T(r.Saved.Value ? "event.item.saved" : "event.item.failed"));
            if (r.Outcome == LifeOutcome.Died) words.Add(Loc.T("event.item.dead"));
            else if (r.Outcome == LifeOutcome.Unconscious) words.Add(Loc.T("event.item.unconscious"));
            string item = string.Join(" ", words.ToArray());
            return Rolls(item, r);
        }
    }
}
