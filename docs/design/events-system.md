# Events system redesign: plan

Status: proposal, not started. Written 2026-12-14, revised the same day after review.

This replaces two things we have today with one system: the mod's own events (`src/Events/`) and the
reading of the game's log (`LogSystem`, the "log" overlay system). Everything the log reader speaks
today becomes an event. It covers events in and out of combat, in areas and on the world map.

## 1. Goals

- One system. A player never has to ask whether something is "a mod event" or "a log line", and
  nothing is spoken twice.
- Built on what the game does, not only on what its log prints: the rule events, the event bus,
  watchers for the things neither reports, and the log's own text where text is all there is.
- Aggregation. One Fireball is one event with many results, not twenty-three damage lines.
- Detail on a dial. The same event can be spoken briefly, in summary, or in full, and the full
  detail is always kept for review whatever was spoken.
- Fully configurable, in layers: a small set of sane controls most people use, and the complete set
  of per-event switches underneath for people who want them.
- Per overlay. An overlay is a settings profile; what events are read, and how, belongs to the
  overlay like the other overlay systems. A few things stay global on purpose (section 4.7).
- Separate behaviour for three states: out of combat, combat in real time with pause, and
  turn-based combat.
- Configurable output per event: speech, sound, both or neither; which voice; positional or not.

Decided:

- Everything the log reader speaks becomes an event, including barks, dialogue and narrative text.
- Crusade army battles keep the game's own log text. They are always turn-based and stay simple, so
  their messages are carried as text events and never get structured aggregation.
- Lines that have voice acting (barks, dialogue): whether we also speak them is a setting.

Not goals: changing what the game's rules do.

## 2. What exists today

- Mod events, about 780 lines. Each event is one class with one spoken line, queued and spoken the
  frame it arrives. No grouping. Covers damage, healing, buffs gained and lost, death, ability
  damage and drain, room changes, and objects appearing or disappearing. Settings per event and per
  source (party, enemy, neutral): enabled, voice, positional, maximum distance. These are global.
- Log reading. One hook on the game's log captures every line as text; about 60 switches, one per
  log message type, decide which are spoken. This is an overlay system, so each overlay can be
  customized to read different message types. It goes quiet while one of our own screens is open,
  except for barks.
- Warnings. A third path: the game's warning messages are spoken the moment they are raised, outside
  both of the above.
- The overlap: damage, healing and death exist in both events and the log, with separate settings
  in two places. Damage is the noisiest: every instance is a line, in both systems.

## 3. How the game sequences things

These answers come from reading the game's code. Phase 0 below checks each of them in the running
game before anything is built on it.

### 3.1 Rules nest, and the nesting is visible

- Every mechanical step is a rule: attack roll, damage, saving throw, skill check, and so on. Even a
  single d20 roll is a rule.
- A rule started while another rule is running is that rule's child. This includes rules started by
  anything reacting to the parent, because reactions run before the parent is finished.
- While we are being told about a rule we can see its parent and the outermost rule.
- There is no "this whole tree is finished" notification, but there is an equivalent: one particular
  hook is the last thing called for a rule, and when it is called for a rule with nothing above it,
  everything nested inside has finished.

### 3.2 Death is never inside the damage

This was the question that decides the design.

- The damage rule only subtracts hit points and remembers itself on the target as "the last damage
  this unit took".
- Death and unconsciousness are decided separately, by a part of the game that checks every unit
  once per frame. It runs after everything that can deal damage that frame.
- So a death arrives after the damage that caused it has completely finished, normally later in the
  same frame, as its own separate event. It is not a child of anything.
- The only link back is that "last damage" note. It is the most recent damage, not necessarily the
  killing blow. If several things hit a unit in one frame, only the last is remembered. For deaths
  with no damage (a death effect, an ability score reduced to nothing) the note is stale or empty.
- The game's own log line for a death names no killer, for the same reason.

Confirmed by tracing a Scorching Ray that dropped a party member: the damage finished as its own
event; the life-state change arrived afterwards in the same frame, outside any rule, and its "last
damage" note pointed at exactly that damage and, through it, at the cast.

Consequence: a group must stay open at least until the end of the frame in which its damage landed,
and a death is attached to the group that holds the unit's last damage. That is reliable for the
common case and wrong only in rare ties, where two different attackers hit the same unit in the same
frame.

### 3.3 Reactions: some are inside, some are not

- Inside (children of the event they react to): effects that trigger on taking damage, on being
  attacked, on a saving throw. Retaliation damage, a parry, a "when hit" effect. These nest
  properly.
- Not inside (they arrive later as separate events, with no link to what provoked them): attacks of
  opportunity, which are queued and run as their own attack a frame or more later; spells cast by a
  reaction, whose effects run later; effects that trigger on death.

Consequence: an attack of opportunity is its own event, marked as one. We can say who made it and
against whom, not what provoked it.

### 3.4 One spell is not one tree

- Casting a spell only starts it. Nothing the spell does is nested inside the cast.
- The effects run afterwards, often over several frames. Fireball flies as a projectile, then
  spreads outward at a fixed speed, so its targets are resolved over most of a second, each as a
  separate tree. Spells with no travel time resolve all targets in one frame.
- For each target, in order: spell resistance, then the saving throw, then the damage. The save and
  the damage are siblings, not parent and child.
- A target that evades takes no damage rule at all, only an "evaded" notification. A target that
  resists produces only the resistance check.
- Everything belonging to one cast shares one object, unique to that cast, and the game announces
  when a cast's effects start and when they have completely finished, plus a start and end for each
  target.

Consequence: a cast is grouped by that shared object, opened at the start notification and closed
at the finish notification, not by nesting and not by time.

### 3.5 Attacks

- One melee swing is one tree: the attack roll, critical confirmation, and the damage, including
  sneak attack and weapon enchantments, which are folded into the same damage.
- One ranged shot is two trees: the attack roll finishes first, and the damage arrives when the
  projectile lands, later. The two are linked by explicit references, so they can be joined.
- A full attack is one command with several swings spread over time by the animation. Each swing
  says which number it is and how many there are. The command announces when it starts and ends.
  With ranged attacks the command can end while arrows are still in flight.

Traced in a real-time fight (five enemies, melee and ranged full attacks, four kills):

- Melee is as described: roll, then a "resolve" step holding the damage, all inside the attack, in
  one frame. The death follows in the same frame, outside, and points back at that damage.
- Ranged: the attack and its roll finish at once. The resolve step with the damage arrives 0.3 to
  0.6 seconds later, and the game's "whole tree finished" marker never fires for it. The resolve
  step itself is the dependable end of a swing: it arrives for melee and ranged, hit or miss.
- A full attack is slow and changes targets. Swings came 1.3 to 1.6 seconds apart; when the target
  died the remaining swings went to another enemy, and the command ended early when nothing was in
  reach. One ranged full attack took fourteen seconds of real time because of a pause.
- Things nested inside a swing: a trip attempt from a bite, a condition applied on hit, a saving
  throw against an on-hit effect. These belong to the swing.
- Noise seen: a feat's buff removed and re-added on every swing (Power Attack, Piranha Strike);
  a burst of "command ended" notices for commands that never started, whenever a target dies;
  knowledge checks on first sight of each creature.
- A miss says what stopped it: armour, shield, dodge, or a plain miss.
- At the end of combat a downed companion returns to consciousness, long after the damage.

### 3.6 Ongoing effects

- Damage over time from a buff ticks on that buff's own six-second clock. There is no global round
  in real time.
- An area effect ticks on its own clock and hits everyone inside in one frame.
- Both can be traced back to the buff or area, and from there to the caster and spell.
- In turn-based mode these tick at the relevant unit's turn.

### 3.7 Things nothing reports

- Create Pit: falling in, lying at the bottom, climbing and escaping are states on the unit that the
  game updates every frame. No notification exists. What can be observed: the Reflex save, the fall
  damage, the climb check, and the state itself, which we would watch.

### 3.8 The game's own log

- It is flat: one line per rule. An attack line does not contain its damage. A spell line does not
  contain its targets.
- It is throttled to five lines a frame and it deliberately delays ranged attack lines, so it is
  not a reliable guide to order.
- The only real aggregation in the game is in crusade battles.

### 3.9 Turn markers

- Combat start and end are announced.
- Turn-based mode announces round start and each unit's turn start. Turn end is not announced; the
  next turn start is the practical signal.
- Real time with pause has no round marker at all.

## 4. Design

### 4.1 The pipeline

1. Sources. Small adapters that produce facts. Four kinds: the rule hook, the event bus, watchers,
   and the game's log (section 4.2).
2. Facts. Plain records: what kind, who did it, to whom, the numbers or the text, the outcome, and
   the grouping key from section 4.3.
3. Grouper. Collects facts into actions and decides when an action is complete.
4. Policy. For a completed action, looks up the engaged overlay's settings for the current state
   and decides: speak, sound, both, nothing; at which detail; in which voice; how urgently.
5. Renderer. Builds the spoken text for the chosen detail from localized templates, or passes the
   game's own text through for text events.
6. Output. The existing speech and audio paths, including positional playback.
7. History. Every action is stored with all its facts, whether or not it was spoken.

Sources never speak. Renderers never look at the game. The grouper is plain logic with no Unity
dependency, so it can be tested with recorded sequences.

### 4.2 The log as a source

The existing hook on the game's log becomes one of the sources. Every log message type is an event
type from the first day, whose content is the game's own localized text.

- The log reader as a separate system disappears in the first phase, not family by family. There is
  one settings tree from then on.
- A family is upgraded in place. When damage gets structured events with grouping, the text version
  of damage is retired in the same change. A given kind of event always has exactly one owner.
- Anything never upgraded keeps working as text. Crusade battle messages stay text permanently.

### 4.3 Actions and their close rules

An action is a group of facts with a key and a rule for when it is finished.

Grouping is only for things that finish together within a short span: one spell's results, one
attack's rolls and damage. It is never used to hold something back. A long-lived effect (a pit, a
cloud, a damage-over-time buff) is not one action; it is a source of many small ones, each spoken
when it happens. What such an event keeps is a label of its cause ("Nenio's Create Pit"), which is
attribution, not grouping. Confirmed by tracing a Create Pit: the game reports the cast finished in
the frame the pit appears, and everything that matters happens over the following forty seconds.

- Cast. Key: the cast's shared object. Opens at the cast (or at the effect start notification, for
  casts with no cast rule). Closes at the finish notification. Holds per target: resisted, save
  result, evaded, damage, conditions applied.
- Swing. Key: the attack object. Closes when its resolve step has finished, which is the same
  signal for melee and ranged, hit or miss. The link from a swing to its command is recorded when
  the swing starts; it cannot be looked up later.
- Full attack. Key: the attack command. Holds its swings. Closes when the command has ended and no
  swing is still waiting for a projectile. It also closes early, and a new one opens for the same
  command, when the target changes or dies: a full attack that kills one enemy and moves to
  another is two short totals, each about one target, and the kill is heard when it happens.
  Defaults (decided): in real time the total, because there is less to listen to and the player
  must keep up; in turn-based each swing, because there is unlimited time to listen. Either mode
  can be set to the other.

General principle behind that default, for every event family: real time gets the shorter form,
turn-based the fuller one.
- Tick. Key: the buff or area, plus the frame. Closes at the end of the frame.
- Burst. Key: the event type, within a short window. For things that arrive together with nothing
  linking them: the items from one container, the party experience line and the six character
  lines that follow it. Closes when the window passes with nothing new.
- Simple. Anything else: one tree or one message, closed at once.

Rules that apply to all of them:

- An action that has received its close signal is held to the end of that frame, so deaths decided
  later in the frame can attach.
- A death, or a unit going unconscious, attaches to the open or just-closed action that holds that
  unit's last damage. If there is none, it is an action of its own.
- Every action has a maximum lifetime, measured in real time, not game time. If the close signal
  never comes (the game does not send it when a cast is cancelled or throws), the action is closed
  and emitted with what it has.
- Pausing emits. The game does not advance a spell's effects while paused, so a cast's finish
  signal waits for the unpause (traced: one arrived thirteen seconds late because the game was
  paused right after the spell landed). A player who pauses wants to hear what has just happened,
  so when the game pauses, every open action that has results is emitted at once. Anything that
  lands after the unpause is spoken as a continuation.
- Attacks of opportunity are swings marked as such. They are not attached to whatever provoked
  them.

### 4.4 When to speak, and how urgently

Stages. A grouped action has up to three moments worth speaking, and each is configured on its own
(output, voice, positional, detail):

- Started. The caster begins casting; the attacker begins a full attack.
- Step. One part finishes: one swing of a full attack, one target of a spell.
- Finished. The whole action is done and its totals are known.

This one mechanism covers the cases that came up in review:

- Real-time casts announce their start (decided). Players often pause when a particular spell
  begins, so the started stage of a cast defaults, in real time, to a positional voice plus a
  sound. It must fire when the caster begins casting, not when the spell goes off; Phase 0 records
  both moments to measure how much warning each kind of spell gives.
- Each attack of a full attack can be spoken as it lands, which suits turn-based mode where the
  animations pace them. That is the step stage of a full attack. The finished stage is then off, or
  a totals-only line, so damage is not spoken twice.
- A spell on many targets defaults to the finished stage only; the step stage is there for anyone
  who wants each target as it resolves.

Simple actions, bursts and text events have only the finished stage.

Timing of the finished stage:

- Turn-based: when the action closes. The game waits, so nothing is lost by waiting.
- Real time and out of combat: when the action closes, subject to a maximum hold of about a second.

Later, not in the first version: a watch list of specific spells whose start is always announced
as urgent with its own sound, whatever the general setting.

Urgency. Each event type has a priority, which the player can change:

- Urgent: feedback to something the player just did ("you can't do that here", a warning). Spoken
  at once, ahead of anything queued.
- Normal: most things.
- Ambient: things that may be dropped when a lot is happening, such as a distant creature's buff.

The game's warnings, a separate path today, become urgent events in this model.

### 4.5 Detail levels

Each structured action kind can be rendered at these levels:

- Off.
- Minimal. For example "Fireball, 5 hit, 2 dead".
- Summary. "Nenio's Fireball: 5 enemies, 127 damage, 3 saved, 2 dead".
- Detailed. The summary, then each target with its result.
- Full. Every roll and modifier, as the game's log tooltips give them.

The same levels apply to a full attack ("Seelah, 3 attacks, 2 hit, 31 damage" down to each roll),
to a damage tick, and so on. Bursts have two forms: a count ("5 items collected") or the full list.
Text events have no levels; they are spoken or not.

Defaults follow three principles, to be tuned with testers, not guessed in advance:

- Time available. Turn-based can afford the summary; real time gets the minimal form; out of combat
  gets the summary.
- Who it concerns. What the party does, and what is done to the party, gets more than what enemies
  and neutrals do to each other.
- Outcomes before mechanics. No default speaks dice rolls; rolls appear only at the full level.

As built in Phase 2, for damage:

- Three levels: minimal, summary, detailed. "Off" is the Announce switch; "full" arrives with the
  rolls in Phase 3. Detail is a setting beside Announce, per source, in every category and event
  that has grouped actions, and it follows the same order as the rest. Defaults: summary, and
  minimal in real-time combat.
- A line is about the creatures it happened TO, as every event has been so far: the target decides
  the voice, the position and the distance, and the target's side decides the switch. A spell that
  hits three enemies and a companion is therefore two lines, each in its own voice.
- Examples, summary: "Seelah hits Ghoul for 8 damage"; "Seelah hits Ghoul 2 times for 17 damage,
  Ghoul dies"; "Nenio's Burning Hands: 3 enemies, 27 damage, 1 dead"; "Nenio's Scorching Ray:
  Ghoul takes 14 damage and dies"; "Nenio's Acid Arrow: Ghoul takes 3 damage"; "Ghoul takes 5
  damage". Minimal: "Seelah hits Ghoul, 8"; "Burning Hands: 3 hit, 1 dead". Detailed adds each
  hit's amount or each target's.
- A hit that does no damage is spoken ("hits Ghoul for no damage"): it is how damage reduction and
  immunity show.
- An attack is one line that carries its outcome, and the game's own attack, projectile and
  attack-of-opportunity lines are retired (added after the first real fight, where the game's "Hit,
  sneak attack!" and our damage arrived as two lines). "Woljif hits Ghoul, 9, sneak attack";
  "Zova hits Ghoul, 24, critical hit, dead"; "Seelah hits Ghoul 2 of 3 times, 15"; "Ghoul misses
  Seelah"; "Attack of opportunity: Ghoul hits Seelah, 5"; "Scorching Ray misses Ghoul". Misses are
  event types of their own, so they can be turned off. A mirror image, concealment or a parry is
  always named; armor, shield, dodge and the weapon are named at the detailed level.
- Army battles keep the game's text for attacks, damage and deaths, as one event type.
- Full attacks have their own setting in the attacks category, with a per-state override: one
  total per target (the default), each attack, or each attack then the total. Turn-based defaults
  to each attack. This stands in for the step and finished stages of 4.4 for attacks.

Whatever a default leaves out is still in the history screen (section 4.8), which is where more
detail is read. A "repeat the last event in more detail" key was considered and rejected: too many
events go off at once for "the last event" to mean anything.

Starting defaults:

- Turn-based. Attacks: each swing as a summary, no closing line for a single attack, totals for a
  full attack. Spells: finished, summary. Cast start: off.
- Real time. Cast start: positional voice and sound. Attacks and spells: finished, minimal.
- Out of combat. Summary.

### 4.6 Text events

For barks, dialogue lines, narrative messages and every log message type we have not structured:

- The content is the game's text, with the speaker where there is one.
- Voice acting. Many barks and dialogue lines are voiced. A setting decides whether we speak a line
  the game is also playing aloud: always, never, or only when there is no voice acting.
- Already presented. Some content is read by one of our own screens: the dialogue screen reads its
  own lines, the loot window its own items. Each event type says whether it is silenced while such
  a screen is open. Barks are never silenced this way, as now; nothing else re-delivers them.

### 4.7 Settings model

Events are an overlay system, like sonar. An overlay is a settings profile.

- Shared defaults, registered once, edited on an Events tab.
- Each overlay follows the shared defaults until the player chooses "customize for this overlay",
  which gives it a private copy of the whole events tree; "reset to defaults" drops it. This is the
  model the other overlay systems already use.
- Each overlay has a mode for events: off or on.
- With no overlay engaged, the invisible default overlay applies, so events are read the same way
  whether or not the player has cycled overlays.
- The three game states live inside each overlay's events tree (decided), not as an overlay chosen
  automatically per state.

Inside one events tree, three layers, each inheriting from the one above:

1. Categories. Attacks, spells, damage, healing, conditions, checks, life and death, combat flow,
   speech and narrative, items and progress, world, crusade. Each has, for each of its stages
   (section 4.4): detail level, output (speech, sound, both, off), voice, positional. And for the
   category as a whole: maximum distance and priority. Each can differ for party, enemy and
   neutral.
2. States. A base that applies everywhere, and three sets of overrides: out of combat, real time,
   turn-based. An override set is empty until the player customizes it.
3. Per event. Every individual event type has its own switches, which follow its category until
   changed. This is the "hundreds of toggles" layer. It is generated from the registry of event
   types, not written by hand, and sits behind an "advanced" group.

Presets: a few named starting points (quiet, standard, everything) that fill in layer 1.

As built in Phase 1 (`src/Events/EventSettings.cs`), in the layout the user asked for after
trying the first one. Three sibling groups, each level carrying its own game-state overrides
beside it, so nothing is listed twice:

1. By source. The basic settings, which always have a value. A source (a "bucket") is who the
   event is about: party, enemy, neutral, "other" (one of our events that concerns no creature)
   and "game messages" (a line from the game's log; spoken one after another on the main speech
   queue, where the others overlap on the events queue). Each has Announce and speech
   configuration; creatures also have positional audio and maximum distance. Last in the group:
   "By game state", holding the same sources for out of combat, real-time and turn-based.
2. By kind of event. Thirteen categories (the twelve of 4.5 plus "warnings and refusals", since
   priority belongs to a category and those are the urgent ones). Each has a priority, the
   sources that occur in it, the burst summary switches, and its own "By game state".
3. Individual events, grouped by category. Each event has priority and its sources (an event
   with one source shows the settings directly), and its own "By game state".

Everything above the basic sources is "follow" until changed. What an event uses in game state
G, most specific first: the event in G, the event, its category in G, its category, the source
in G, the source. Priority follows the same order without the source level.

- Voice acting is an on/off setting ("read lines the game voices aloud"); "never" was the same as
  turning barks off.
- Defaults are today's: everything on, in every state. The old "Default Realtime With Pause"
  message preset is gone (Phase 6 replaced it).

Global on purpose, not per overlay:

- The voices themselves (speech configurations) and volumes, which already live on their own tabs.
- History: one record of what happened, whatever any overlay chose to speak.
- The list of event types.

### 4.8 History

A review screen that is a tree: recent actions at the top level, each expanding to its steps or
targets, and each of those to its rolls and modifiers. Text events appear as their text. It covers
everything, since everything is an event, and it is the way to get more detail than was spoken.

### 4.9 Watchers

For things nothing reports, a watcher compares state from frame to frame and produces facts. The
first is the pit. Watchers are expensive to write compared with the rest and are added one by one,
on request.

The pit, as traced: each creature's fall is its own small action. It starts when the watcher sees
the creature begin to fall, which is the moment worth announcing; the fall damage arrives about two
seconds later and is its step; it ends when the creature lands. A creature standing on the edge
saves again every round, and one at the bottom makes a climb check every round: those are separate
events, quiet by default. When the pit ends everyone is released at once.

### 4.10 Where it runs

In areas and on the world map, as the log reader does now. Location, travel and time messages come
from the world map.

## 5. Coverage

Every family, where its facts come from, and how it groups. "Text" means it starts and may stay as
the game's log text.

Combat:

- Weapon attacks: rules. Swing and full attack.
- Attacks of opportunity: rules plus a bus notification. Swing, marked.
- Chance rolls (concealment, fortification): rules. Inside the swing.
- Arrow deflection, evasion: bus. Inside the swing or cast.
- Combat maneuvers: rules. Simple.
- Initiative: rules. Burst at combat start.
- Combat started and ended, rounds, turns: bus. Simple.
- Fake death, stealth spotted, hit dice restrictions: text, then bus. Simple.
- Ability uses: rules plus the cast notifications. Cast.

Magic:

- Spell casts: rules plus the cast notifications. Cast.
- Saving throws, spell resistance: rules. Inside the cast, or simple.
- Concentration, casting defensively, dispel, spell turning: rules. Inside the cast, or simple.
- Conditions gained and lost, immunity: bus and rules. Inside a cast when caused by one; simple
  otherwise. Keeps today's de-duplication.
- Kineticist burn: text, then rules. Simple.
- Ability damage and its healing, energy drain and its healing: rules. As damage.

Damage and life:

- Damage: rules. Inside a swing, cast or tick; simple otherwise.
- Healing: rules. Inside a cast, or simple.
- Death and unconsciousness: bus. Attached, or simple.

Checks:

- Skill checks, perception, pick lock, disarm trap, skinning: rules. Simple.

Speech and narrative:

- Barks, dialogue lines, dialogue history, dialogue started, narrative messages: text. Simple.
- Alignment shifts: text. Simple.

Items and progress:

- Items collected, item identification: text. Burst.
- Party and character experience: text. Burst.
- Equipment changes, encumbrance, special features changed: text. Simple.
- Rest finished, game time advanced, location: text. Simple.
- Interaction restrictions: text. Simple, urgent.
- Warnings: bus. Simple, urgent.

World:

- Room changed, objects appearing: as today. Simple.
- Area effects appearing, ending, a unit entering one: bus. Simple.
- Pit: watcher.

Crusade:

- Morale: text. Simple.
- Army battle turns, skipped and postponed turns, battle morale, resurrections, unit deaths: text,
  permanently.

## 6. Phases

Each phase ends with the system usable.

- Phase 0, tracing (done except as noted). Traced: a simple cast, Create Pit, a cone spell on
  three targets, a spell that dropped a party member, and a real-time fight with melee and ranged
  full attacks and four kills. Not yet traced: an attack of opportunity, a damage-over-time
  effect, a death effect, and anything in turn-based mode. The tracer stays (`POST /trace on`),
  so these are traced when the phase that needs them begins. Original scope: a developer-only tracer that writes every fact and every proposed group to a
  file, with nothing spoken. Run real fights: a Fireball on a crowd, a melee full attack, a ranged
  full attack, an attack of opportunity, a damage-over-time effect, a pit, a kill by damage and a
  kill by a death effect. Confirm section 3 against what actually happens. Any design change comes
  out of this, before code is built on it.
- Phase 1, core and the log as a source (built 2026-12-15, not yet tried by ear). The pipeline, text events for every log message type, the
  burst group, priorities with warnings folded in, the voice-acting and already-presented rules,
  and the settings model as an overlay system with categories and states. At the end of this phase
  the log reader is gone and the player hears what they hear today, from one system.
- Phase 2, damage (built 2026-12-15; checked with automated tests on the traced sequences and
  with simulated fights, not yet in a real fight). The remaining group kinds (cast, swing, full
  attack, tick), death attachment, and structured damage with detail levels. This is the family
  that causes the most noise, and it exercises every part of the grouper. The grouper is
  `src/Events/Grouping/ActionGrouper.cs` (no game types; tests in `tests/ActionGrouperTests.cs`),
  fed by `src/Events/CombatSource.cs`, rendered by `src/Events/ActionRenderer.cs`. Event types:
  weapon attack damage, spell and ability damage, other damage; death, falling unconscious,
  getting back up. The game's own damage and death lines are retired. Outcomes of attack rolls were
  moved up from Phase 3. `POST /events sim:<scenario>` plays a made-up attack,
  spell or death through the pipeline with no effect on the game.
- Phases 3 and 4, attacks and spells; conditions, healing, ability damage and drain (built together
  2026-12-15; checked with simulated actions only, not yet with real casts). Everything a spell does
  joins its one line per side: damage, healing, conditions, ability damage, negative levels, saves,
  resistance, immunity, evasion. Each of those is still an event type with its own switch, which
  also decides whether it is part of the line; the weightiest one present names the line (damage,
  then healing, ability damage, negative levels, conditions, and so on). Casting is an event of its
  own, about the caster: announced when it begins (the real-time default; traced at one to two
  seconds before it goes off) or when it takes effect (elsewhere), a choice in the spells category
  with a per-state override; failing and being interrupted are a separate type. The aim of a party
  member's spell is named, an opponent's is not (the game does not show it). Rolls are the "full"
  detail level. Retired game lines: casts, ability uses, resistance, saves, evasion, healing,
  ability damage and drain and their healing, immunity. Still the game's text: concentration,
  casting defensively, dispelling, spell turning, burn. (Maneuvers were converted on 2026-12-15.)
  A result is skipped when the cast was announced as it took effect, named the same creature, and
  all that happened is the condition the spell is named after ("Seelah uses Smite Evil on Schir").
  What a weapon attack causes to its target besides damage joins the attack's line (2026-12-15): "Woljif
  hits Succubus for 6 damage, sneak attack; Reflex failed; gains Bewildering Injury, Staggered". The
  game runs these at the attack roll, at the arrow's landing or after the attack's result, always with
  the attack on its stack of rules, which is how they are recognised. Extra damage dealt by such an
  effect, and anything done to a creature other than the target, is still its own line.
- Phase 5, checks and combat flow. Built 2026-12-15, checked against the game's log of a real fight. Combat start and
  end, rounds (the surprise round included), the turn order, and turns are events of their own
  (`CombatFlow`, with turns raised by `CombatMode.TickTurn`). They use the "text" bucket, so they are
  spoken one after another: their order is what they say. The game reports round 1 from inside its
  combat-started signal, so whichever arrives first announces the start. The turn order waits two
  frames after the rolls, because the game sorts its list on its next update. Skill checks of the
  same skill and difficulty made together are one line (`CheckSource`, hooked where the game's log
  turns a check into text, after the log's own filters). Still the game's text: perception finds,
  pick lock, disarm trap, skinning, stealth spotted.
  Creatures not yet in view are left out of the turn order and told when they appear ("Joining the
  turn order"). After that fight the user asked for names in turn-based mode: the detailed level now
  names everyone under what happened to them ("Zova, Ulbrig gain Stinking Cloud; Seelah saved; Zova,
  Ulbrig failed to save") in place of the counts, and is the turn-based default except for attacks.
- Phase 6, per-event settings layer (done in Phase 1), presets, and the history screen. DONE.
  History screen built 2026-12-15 (`src/Screens/EventHistoryScreen.cs`, Ctrl+H or the HUD's windows
  list). Newest first; filters for spoken, not spoken and each category present. An entry opens up to
  its steps (creature by creature when there are several), and those to the game's own breakdown of
  the roll: the hover text of its combat log, asked for from the rule itself a frame or two after the
  event and parsed into levels (`src/Events/Grouping/Outline.cs`, tested); each sum opens up to the
  modifiers behind it, which the game lists in blocks further down. Space describes the spell,
  condition or item. Unspoken events say why. Entries are text only (`src/Events/EventHistory.cs`, at
  most 1000) and let go of the game's objects when an area unloads.
  Presets built 2026-12-15 (`src/Events/EventPresets.cs`): quiet, standard (the defaults) and
  everything, on the Events tab, in each overlay's own copy, and in the basic settings. Nothing
  stores which one is chosen: each is an events tree of its own, choosing one copies its values, and
  the name shown comes from comparing the trees, so any change reads as Custom and undoing it reads
  as the preset again. Voices and positional audio are not part of a preset. Quiet is the short
  form without a short list of combat bookkeeping; loot, experience, checks, barks, rooms,
  conditions ending and hits on neutrals (people to protect) are needed always and stay on (the user's call). `POST presets` to `/events` checks every
  option against every preset. The old "Game message preset" dropdown is gone.
- Phase 7, sounds per event and outcome.
- Phase 8, watchers, starting with the pit.

The existing mod events keep working until the phase that replaces each of them.

## 7. Risks

- Timing in real time. Speaking at the end of an action is later than today. The maximum hold and
  the optional opening line are the mitigations; Phase 0 measures how long real actions take.
- Attribution of deaths in ties. Accepted: rare, and no worse than the game.
- Missing close signals. Covered by the maximum lifetime.
- Size of the job. The game has about 64 kinds of rule and several hundred kinds of notification.
  We write structured events only for the families listed in section 5, not for all of them. The
  rest are mostly internal bookkeeping the player never needs to hear, and anything among them
  that the game does print to its log still reaches the player as a text event.
- Settings size. Layer 3 will be large, and it exists once in the shared defaults and again in
  every overlay that customizes events. It is generated, and hidden unless asked for.
- Saved settings. Moving the log reader's switches and the current event settings into the new
  tree resets them; the project does not write settings migrations.
- Knowing a line is voice-acted. The setting in section 4.6 needs a reliable test for whether the
  game is playing a line aloud. Phase 1 has to establish that test.

## 8. Open decisions

- The starting defaults in section 4.5: agreed in principle, exact values to be tuned with testers.
- Whether real-time combat should, out of the box, leave out the game's attack, spell and damage
  messages (the old "Default Realtime With Pause" preset). Phase 1 kept everything on.
- The dialogue screen reads its own lines; the "read voiced lines" setting covers barks only so far.
- Turn-based mode is still untraced. If the game counts as paused while actions play out there,
  the "pausing emits" rule would break groups up; to check in the first turn-based fight.

Decided: attack and spell lines follow the target, for voice, position and settings ("Wolf hits
Seelah" is in the party voice, at Seelah).

Decided since the first draft: the history screen sits beside the current log review screen until
the new system is known to be working; the facts model is expected to change as phases land and
should stay easy to refactor.
