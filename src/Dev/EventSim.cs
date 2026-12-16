#if DEBUG
using System.Collections.Generic;
using Kingmaker;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic;
using UnityEngine;
using WrathAccess.Events;

namespace WrathAccess.Dev
{
    /// <summary>
    /// Dev-only: feeds the events pipeline a made-up fight using real creatures as names, with no
    /// effect on the game, so grouping, settings, wording and voices can be checked without one.
    /// POST /events sim:&lt;scenario&gt;[:enemy] ; "enemy" makes the victims creatures that are not
    /// in the party (anything in the area, corpses included), otherwise they are party members.
    /// Scenarios: rolls, trip, tripgood, tripimmune, bitetrip, overrun, dominate, failed, saveonly, swing, zero, miss, injury, injury2, injurykill, sneak, crit, aoo, raymiss, raymixed, save, resist, saves, heal, heals, bless, blesses, blind, blinds, drain, immune, cloud, castline, castbuff, castfoe, full, fullkill, cast, cast1, checks, check, order, tick, simple, death, recovered.
    /// </summary>
    internal static class EventSim
    {
        // The newest line of the game's combat log whose hover text holds this.
        private static void Borrow(ModEvent e, string holds)
        {
            var vm = Game.Instance?.RootUiContext?.InGameVM?.StaticPartVM?.CombatLogVM;
            var channels = HarmonyLib.AccessTools.Field(typeof(Kingmaker.UI.MVVM._VM.CombatLog.CombatLogVM), "m_Channels")?.GetValue(vm)
                as List<Kingmaker.UI.Models.Log.CombatLog_ThreadSystem.CombatLogChannel>;
            if (channels == null) return;
            foreach (var c in channels)
                for (int i = c.Messages.Count - 1; i >= 0; i--)
                {
                    var m = c.Messages[i];
                    if (!(m.Tooltip is Kingmaker.UI.MVVM._VM.Tooltip.Templates.TooltipTemplateSimple t) || t.Description == null || !t.Description.Contains(holds)) continue;
                    e.Explain(() => m, nested: holds.StartsWith("Damage"));
                    return;
                }
        }

        public static string Run(string spec)
        {
            var parts = spec.Split(':');
            string scenario = parts[0];
            bool enemy = parts.Length > 1 && parts[1] == "enemy";

            var party = new List<UnitEntityData>();
            foreach (var u in Game.Instance.Player.Party) party.Add(u);
            if (party.Count < 4) return "need a party of 4";
            var a = party[0];
            var v = new List<UnitEntityData>();
            if (enemy)
            {
                foreach (var u in Game.Instance.State.Units)
                    if (!u.IsPlayerFaction && v.Count < 3) v.Add(u);
                if (v.Count < 3) return "need 3 creatures outside the party in the area (have " + v.Count + ")";
            }
            else { v.Add(party[1]); v.Add(party[2]); v.Add(party[3]); }

            var g = EventDispatcher.Actions;
            float now = Time.realtimeSinceStartup;
            var mode = CombatSource.CurrentFullAttackMode();
            switch (scenario)
            {
                case "swing":
                case "zero":
                {
                    var swing = new object();
                    g.SwingStarted(swing, null, v[0], mode, now);
                    g.Damage(Dmg("attack", v[0], a, scenario == "zero" ? 0 : 8, null), new object(), swing, null, null, now);
                    g.SwingResolved(swing, now);
                    break;
                }
                case "miss":
                {
                    var swing = new object();
                    g.SwingStarted(swing, null, v[0], mode, now);
                    g.Damage(new DamageFact("attack_miss", v[0], a, 0, null) { Missed = true, Weapon = "Longsword", Reason = "stopped by armor", RaisedAt = now }, null, swing, null, null, now);
                    g.SwingResolved(swing, now);
                    break;
                }
                case "injury":  // what a hit causes, before its damage and after its result
                case "injury2": // ... over a full attack
                case "injurykill":
                {
                    var command = scenario == "injury2" ? new object() : null;
                    for (int i = 0; i < (command == null ? 1 : 2); i++)
                    {
                        var swing = new object();
                        var id = new object();
                        g.SwingStarted(swing, command, v[0], mode, now);
                        g.Damage(new EffectFact(EffectKind.Gained, v[0], a, null, 0, "Bewildering Injury") { RaisedAt = now }, null, swing, null, null, now);
                        g.Damage(new DamageFact("attack", v[0], a, 6 + i, null) { Weapon = "Sickle", Sneak = true, RaisedAt = now }, id, swing, null, null, now);
                        g.SwingResolved(swing, now);
                        g.Damage(new EffectFact(EffectKind.FailedSave, v[0], a, null, 0, "Reflex") { Rolled = 8, Against = 16, RaisedAt = now }, null, swing, null, null, now);
                        g.Damage(new EffectFact(EffectKind.Gained, v[0], a, null, 0, "Staggered") { RaisedAt = now }, null, swing, null, null, now);
                        if (scenario == "injurykill") g.Life(new LifeFact(v[0], UnitLifeState.Conscious, LifeOutcome.Died), v[0], id, true, now);
                    }
                    if (command != null) g.CommandEnded(command);
                    break;
                }
                case "sneak":
                case "crit":
                case "aoo":
                {
                    var swing = new object();
                    var id = new object();
                    g.SwingStarted(swing, null, v[0], mode, now);
                    g.Damage(new DamageFact("attack", v[0], a, 9, null)
                    {
                        Weapon = "Sickle", RaisedAt = now, Sneak = scenario == "sneak", Critical = scenario == "crit", Opportunity = scenario == "aoo",
                    }, id, swing, null, null, now);
                    if (scenario == "crit") g.Life(new LifeFact(v[0], UnitLifeState.Conscious, LifeOutcome.Died), v[0], id, true, now);
                    g.SwingResolved(swing, now);
                    break;
                }
                case "raymiss":
                case "raymixed":
                {
                    var cast = new object();
                    g.CastStarted(cast, now);
                    if (scenario == "raymixed") g.Damage(new DamageFact("spell_result", v[0], a, 14, "Scorching Ray") { Critical = true, RaisedAt = now }, new object(), null, cast, null, now);
                    g.Damage(new DamageFact("spell_miss", v[0], a, 0, "Scorching Ray") { Missed = true, RaisedAt = now }, null, null, cast, null, now);
                    g.CastEnded(cast);
                    break;
                }
                case "save":
                case "resist":
                case "heal":
                case "bless":
                case "blind":
                case "drain":
                case "immune":
                    Cast(g, now, cast => SimEffects(g, cast, scenario, a, v[0], now));
                    break;
                case "saves":
                case "heals":
                case "blesses":
                case "blinds":
                    Cast(g, now, cast =>
                    {
                        SimEffects(g, cast, scenario, a, v[0], now);
                        SimEffects(g, cast, scenario == "saves" ? "resist" : scenario, a, v[1], now);
                        SimEffects(g, cast, scenario == "saves" ? "failed" : scenario == "blinds" ? "saveonly" : scenario, a, v[2], now);
                    });
                    break;
                case "rolls":     // three arrows, with real breakdowns borrowed from the game's log
                {
                    var command = new object();
                    for (int i = 0; i < 3; i++)
                    {
                        var swing = new object();
                        g.SwingStarted(swing, command, v[0], mode, now);
                        var d = new DamageFact(i == 1 ? "attack_miss" : "attack", v[0], a, i == 1 ? 0 : 8 + i, null) { Weapon = "Longbow", RaisedAt = now, Rolled = 22 - i, Against = 21, Missed = i == 1 };
                        Borrow(d, "Armor Class: ");
                        if (i != 1) Borrow(d, "Damage result: ");
                        g.Damage(d, new object(), swing, null, null, now);
                        g.SwingResolved(swing, now);
                    }
                    g.CommandEnded(command);
                    break;
                }
                case "trip":      // tried as an action of its own
                case "tripgood":
                    g.Damage(new EffectFact(scenario == "trip" ? EffectKind.FailedManeuver : EffectKind.Maneuver, v[0], a, null, 0, "Trip")
                        { RaisedAt = now, Rolled = 14, Against = 22 }, null, null, null, null, now);
                    break;
                case "tripimmune":
                    g.Damage(new EffectFact(EffectKind.FailedManeuver, v[0], a, null, 0, "Trip") { RaisedAt = now, Reason = "immune" }, null, null, null, null, now);
                    break;
                case "bitetrip":  // ... and after a hit
                {
                    var swing = new object();
                    g.SwingStarted(swing, null, v[0], mode, now);
                    g.Damage(new DamageFact("attack", v[0], a, 6, null) { Weapon = "Bite", RaisedAt = now }, new object(), swing, null, null, now);
                    g.SwingResolved(swing, now);
                    g.Damage(new EffectFact(EffectKind.FailedManeuver, v[0], a, null, 0, "Trip") { RaisedAt = now, Rolled = 14, Against = 22 }, null, swing, null, null, now);
                    break;
                }
                case "overrun":
                    Cast(g, now, cast =>
                    {
                        for (int i = 0; i < v.Count; i++)
                            g.Damage(new EffectFact(i == 2 ? EffectKind.FailedManeuver : EffectKind.Maneuver, v[i], a, "Overrun", 0, "Overrun") { RaisedAt = now }, null, null, cast, null, now);
                    });
                    break;
                case "dominate":
                    Cast(g, now, cast =>
                    {
                        g.Damage(new EffectFact(EffectKind.FailedSave, v[0], a, "Dominate Person", 0, "Will") { RaisedAt = now, Rolled = 9, Against = 19 }, null, null, cast, null, now);
                        g.Damage(new EffectFact(EffectKind.Gained, v[0], a, "Dominate Person", 0, "Domination") { RaisedAt = now }, null, null, cast, null, now);
                    });
                    break;
                case "failed":
                case "saveonly":
                    Cast(g, now, cast => SimEffects(g, cast, scenario, a, v[0], now));
                    break;
                case "cloud": // some are caught, some save, two of them of the same name
                    Cast(g, now, cast =>
                    {
                        for (int i = 0; i < v.Count; i++)
                            g.Damage(new EffectFact(i == 2 ? EffectKind.Saved : EffectKind.FailedSave, v[i], a, "Stinking Cloud", 0, "Fortitude") { RaisedAt = now, Rolled = 10 + i * 4, Against = 17 }, null, null, cast, null, now);
                        for (int i = 0; i < 2; i++)
                            g.Damage(new EffectFact(EffectKind.Gained, v[i], a, "Stinking Cloud", 0, "Stinking Cloud") { RaisedAt = now }, null, null, cast, null, now);
                    });
                    break;
                case "castbuff": // the result says nothing new ...
                case "castfoe":  // ... unless there was a save
                {
                    var cast = new object();
                    g.CastStarted(cast, now);
                    string spell = scenario == "castbuff" ? "Bless" : "Blinded";
                    var line = new CastFact(CastFact.Stage.Cast, a, spell, true, v[0]);
                    EventDispatcher.Raise(line);
                    EventDispatcher.CastAnnounced(cast, line);
                    if (scenario == "castfoe")
                        g.Damage(new EffectFact(EffectKind.FailedSave, v[0], a, spell, 0, "Will") { RaisedAt = now }, null, null, cast, null, now);
                    g.Damage(new EffectFact(EffectKind.Gained, v[0], a, spell, 0, spell) { RaisedAt = now }, null, null, cast, null, now);
                    g.CastEnded(cast);
                    break;
                }
                case "castline":
                    EventDispatcher.Raise(new CastFact(CastFact.Stage.Cast, a, "Divine Zap", true, v[0]));
                    EventDispatcher.Raise(new CastFact(CastFact.Stage.Cast, v[0], "Divine Zap", true, a));
                    EventDispatcher.Raise(new CastFact(CastFact.Stage.Cast, a, "Potion of Cure Light Wounds", false, a));
                    EventDispatcher.Raise(new CastFact(CastFact.Stage.Interrupted, a, "Divine Zap", true, null));
                    EventDispatcher.Raise(new CastFact(CastFact.Stage.Failed, a, "Divine Zap", true, null));
                    break;
                case "full":
                case "fullkill":
                {
                    var command = new object();
                    Swing(g, command, a, v[0], 8, mode, now, false);
                    Swing(g, command, a, v[0], scenario == "full" ? -1 : 9, mode, now, scenario == "fullkill");
                    Swing(g, command, a, scenario == "full" ? v[0] : v[1], 7, mode, now, false);
                    g.CommandEnded(command);
                    break;
                }
                case "cast":
                {
                    var cast = new object();
                    g.CastStarted(cast, now);
                    g.Damage(Dmg("spell_result", v[0], a, 9, "Burning Hands"), new object(), null, cast, null, now);
                    var killing = new object();
                    g.Damage(Dmg("spell_result", v[1], a, 9, "Burning Hands"), killing, null, cast, null, now);
                    g.Life(new LifeFact(v[1], UnitLifeState.Conscious, LifeOutcome.Died), v[1], killing, true, now);
                    g.Damage(Dmg("spell_result", v[2], a, 4, "Burning Hands"), new object(), null, cast, null, now);
                    // One of the caster's own side caught in it: a second line, in that side's voice.
                    g.Damage(Dmg("spell_result", party[1], a, 4, "Burning Hands"), new object(), null, cast, null, now);
                    g.CastEnded(cast);
                    break;
                }
                case "cast1":
                {
                    var cast = new object();
                    g.CastStarted(cast, now);
                    var id = new object();
                    g.Damage(Dmg("spell_result", v[0], a, 14, "Scorching Ray"), id, null, cast, null, now);
                    g.Life(new LifeFact(v[0], UnitLifeState.Conscious, LifeOutcome.Unconscious), v[0], id, true, now);
                    g.CastEnded(cast);
                    break;
                }
                case "tick":
                    g.Damage(Dmg("damage", v[0], a, 3, "Acid Arrow"), new object(), null, null, new object(), now);
                    break;
                case "checks":
                    CheckSource.Add(party[0], Kingmaker.EntitySystem.Stats.StatType.SkillLoreReligion, true, 22, 18);
                    CheckSource.Add(party[1], Kingmaker.EntitySystem.Stats.StatType.SkillLoreReligion, true, 19, 18);
                    CheckSource.Add(party[2], Kingmaker.EntitySystem.Stats.StatType.SkillLoreReligion, false, 9, 18);
                    break;
                case "check":
                    CheckSource.Add(a, Kingmaker.EntitySystem.Stats.StatType.SkillThievery, true, 25, 20);
                    break;
                case "order":
                {
                    var rolls = new List<KeyValuePair<UnitEntityData, int>>();
                    int roll = 9;
                    foreach (var u in party) rolls.Add(new KeyValuePair<UnitEntityData, int>(u, roll = (roll * 7) % 23));
                    EventDispatcher.Raise(new TurnOrderEvent(CombatFlow.OrderLine(rolls, false)));
                    break;
                }
                case "simple":
                    g.Damage(Dmg("damage", v[0], null, 5, null), new object(), null, null, null, now);
                    break;
                case "death":
                    g.Life(new LifeFact(v[0], UnitLifeState.Conscious, LifeOutcome.Died), v[0], null, true, now);
                    break;
                case "recovered":
                    g.Life(new LifeFact(v[0], UnitLifeState.Unconscious, LifeOutcome.Recovered), v[0], null, false, now);
                    break;
                default:
                    return "no such scenario";
            }
            return "simulated " + scenario + " (full attacks: " + mode + ")";
        }

        private static void Cast(WrathAccess.Events.Grouping.ActionGrouper<ModEvent> g, float now, System.Action<object> body)
        {
            var cast = new object();
            g.CastStarted(cast, now);
            body(cast);
            g.CastEnded(cast);
        }

        // What one spell does to one creature.
        private static void SimEffects(WrathAccess.Events.Grouping.ActionGrouper<ModEvent> g, object cast, string what,
            UnitEntityData a, UnitEntityData t, float now)
        {
            void Fx(string label, EffectKind kind, int amount = 0, string name = null, int? roll = null, int against = 0)
                => g.Damage(new EffectFact(kind, t, a, label, amount, name) { RaisedAt = now, Rolled = roll, Against = against }, null, null, cast, null, now);
            switch (what)
            {
                case "save": case "saves":
                    Fx("Fireball", EffectKind.Penetrated, 0, null, 19, 15);
                    Fx("Fireball", EffectKind.Saved, 0, "Reflex", 21, 17);
                    g.Damage(Dmg("spell_result", t, a, 9, "Fireball"), new object(), null, cast, null, now);
                    break;
                case "failed":
                    Fx("Fireball", EffectKind.FailedSave, 0, "Reflex", 9, 17);
                    g.Damage(Dmg("spell_result", t, a, 18, "Fireball"), new object(), null, cast, null, now);
                    break;
                case "resist": Fx("Fireball", EffectKind.Resisted, 0, null, 12, 15); break;
                case "heal": case "heals": Fx("Channel Energy", EffectKind.Healed, 11); break;
                case "bless": case "blesses": Fx("Bless", EffectKind.Gained, 0, "Bless"); break;
                case "blind": case "blinds":
                    Fx("Glitterdust", EffectKind.FailedSave, 0, "Will", 8, 16);
                    Fx("Glitterdust", EffectKind.Gained, 0, "Blinded");
                    break;
                case "saveonly": Fx("Glitterdust", EffectKind.Saved, 0, "Will", 18, 16); break;
                case "drain":
                    Fx("Enervation", EffectKind.EnergyDrain, 2);
                    Fx("Enervation", EffectKind.StatDamage, 3, "Strength");
                    break;
                case "immune": Fx("Sleep", EffectKind.Immune); break;
            }
        }

        private static DamageFact Dmg(string type, UnitEntityData target, UnitEntityData actor, int amount, string label)
            => new DamageFact(type, target, actor, amount, label) { RaisedAt = Time.realtimeSinceStartup };

        // One attack of a full attack; amount below zero = a miss.
        private static void Swing(WrathAccess.Events.Grouping.ActionGrouper<ModEvent> g, object command, UnitEntityData a,
            UnitEntityData target, int amount, WrathAccess.Events.Grouping.FullAttackMode mode, float now, bool kills)
        {
            var swing = new object();
            g.SwingStarted(swing, command, target, mode, now);
            if (amount >= 0)
            {
                var id = new object();
                g.Damage(Dmg("attack", target, a, amount, null), id, swing, null, null, now);
                if (kills) g.Life(new LifeFact(target, UnitLifeState.Conscious, LifeOutcome.Died), target, id, true, now);
            }
            else g.Damage(new DamageFact("attack_miss", target, a, 0, null) { Missed = true, RaisedAt = now }, null, swing, null, null, now);
            g.SwingResolved(swing, now);
        }
    }
}
#endif
