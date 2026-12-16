using System.Collections.Generic;
using System.Linq;
using WrathAccess.Events.Grouping;
using Xunit;

namespace WrathAccess.Tests
{
    /// <summary>
    /// The events grouper, replaying the sequences traced in the running game
    /// (docs/design/events-system.md, section 3). Facts are plain strings; "frames" are calls to
    /// Tick, which runs before the game does anything in a frame.
    /// </summary>
    public class ActionGrouperTests
    {
        private readonly ActionGrouper<string> _g = new ActionGrouper<string>();
        private float _now;

        private List<ActionGroup<string>> Frame(float seconds = 0.016f, bool paused = false)
        {
            _now += seconds;
            var closed = new List<ActionGroup<string>>();
            _g.Tick(_now, paused, closed);
            return closed;
        }

        private static string Show(ActionGroup<string> g)
            => g.Kind + "[" + string.Join(",", g.Facts) + "]" + (g.Lives.Count > 0 ? "+" + string.Join(",", g.Lives) : "") + ":" + g.Closed;

        [Fact]
        public void Melee_swing_is_one_action_and_takes_the_death_decided_later_in_the_frame()
        {
            object swing = new object(), wolf = new object(), blow = new object();
            _g.SwingStarted(swing, null, wolf, FullAttackMode.Total, _now);
            _g.Damage("8", blow, swing, null, null, _now);
            _g.SwingResolved(swing, _now);
            _g.Life("wolf dies", wolf, blow, true, _now); // after the swing, same frame, outside any rule

            var closed = Frame();
            Assert.Equal("Swing[8]+wolf dies:Finished", Show(Assert.Single(closed)));
            Assert.Empty(Frame());
            Assert.Equal(0, _g.OpenCount);
        }

        [Fact]
        public void Miss_produces_nothing()
        {
            object swing = new object();
            _g.SwingStarted(swing, null, new object(), FullAttackMode.Total, _now);
            _g.SwingResolved(swing, _now);
            Assert.Empty(Frame());
        }

        [Fact]
        public void Misses_count_towards_a_full_attack_and_do_not_take_deaths()
        {
            object command = new object(), wolf = new object(), s1 = new object(), s2 = new object(), blow = new object();
            _g.SwingStarted(s1, command, wolf, FullAttackMode.Total, _now);
            _g.Damage("miss", null, s1, null, null, _now);
            _g.SwingResolved(s1, _now);
            Assert.Empty(Frame(1.4f));
            _g.SwingStarted(s2, command, wolf, FullAttackMode.Total, _now);
            _g.Damage("9", blow, s2, null, null, _now);
            _g.SwingResolved(s2, _now);
            _g.Life("dies", wolf, blow, true, _now);
            Assert.Equal("FullAttack[miss,9]+dies:TargetDown", Show(Assert.Single(Frame())));
        }

        [Fact]
        public void What_a_hit_causes_belongs_to_the_swing_whenever_the_game_runs_it()
        {
            object swing = new object(), wolf = new object();
            _g.SwingStarted(swing, null, wolf, FullAttackMode.Total, _now);
            _g.Damage("injury", null, swing, null, null, _now); // at the attack roll, before the damage
            Assert.Empty(Frame(0.4f));                          // (an arrow lands later)
            _g.Damage("6", new object(), swing, null, null, _now);
            _g.SwingResolved(swing, _now);
            _g.Damage("save", null, swing, null, null, _now);   // at the end of the attack, after its result
            Assert.Equal("Swing[injury,6,save]:Finished", Show(Assert.Single(Frame())));
            Assert.Empty(Frame());
        }

        [Fact]
        public void Ranged_swing_waits_for_the_arrow()
        {
            object swing = new object(), wolf = new object();
            _g.SwingStarted(swing, null, wolf, FullAttackMode.Total, _now); // the roll finishes at once
            Assert.Empty(Frame());
            Assert.Empty(Frame(0.4f));
            _g.Damage("6", new object(), swing, null, null, _now);          // the arrow lands 0.4 s later
            _g.SwingResolved(swing, _now);
            Assert.Equal("Swing[6]:Finished", Show(Assert.Single(Frame())));
        }

        [Fact]
        public void Full_attack_total_is_one_action_per_target()
        {
            object command = new object(), wolfA = new object(), wolfB = new object();
            // 1 of 3 on wolf A, which dies; 2 and 3 of 3 on wolf B (traced: Zova).
            object s1 = new object(), blow1 = new object();
            _g.SwingStarted(s1, command, wolfA, FullAttackMode.Total, _now);
            _g.Damage("7", blow1, s1, null, null, _now);
            _g.SwingResolved(s1, _now);
            _g.Life("A dies", wolfA, blow1, true, _now);
            Assert.Equal("FullAttack[7]+A dies:TargetDown", Show(Assert.Single(Frame())));

            Assert.Empty(Frame(1.4f));
            object s2 = new object();
            _g.SwingStarted(s2, command, wolfB, FullAttackMode.Total, _now);
            _g.Damage("5", new object(), s2, null, null, _now);
            _g.SwingResolved(s2, _now);
            Assert.Empty(Frame());       // still attacking: nothing yet

            Assert.Empty(Frame(1.4f));
            object s3 = new object();
            _g.SwingStarted(s3, command, wolfB, FullAttackMode.Total, _now);
            _g.Damage("6", new object(), s3, null, null, _now);
            _g.SwingResolved(s3, _now);
            _g.CommandEnded(command);
            Assert.Equal("FullAttack[5,6]:Finished", Show(Assert.Single(Frame())));
            Assert.Equal(0, _g.OpenCount);
        }

        [Fact]
        public void Full_attack_total_closes_when_the_target_changes_without_a_death()
        {
            object command = new object(), a = new object(), b = new object();
            object s1 = new object(), s2 = new object();
            _g.SwingStarted(s1, command, a, FullAttackMode.Total, _now);
            _g.Damage("7", new object(), s1, null, null, _now);
            _g.SwingResolved(s1, _now);
            Frame(1.4f);
            _g.SwingStarted(s2, command, b, FullAttackMode.Total, _now);
            Assert.Equal("FullAttack[7]:TargetChanged", Show(Assert.Single(Frame())));
        }

        [Fact]
        public void Full_attack_total_waits_for_an_arrow_still_in_flight_after_the_command_ends()
        {
            object command = new object(), wolf = new object(), s1 = new object();
            _g.SwingStarted(s1, command, wolf, FullAttackMode.Total, _now);
            _g.CommandEnded(command);          // the command can end while the arrow flies
            Assert.Empty(Frame(0.3f));
            _g.Damage("6", new object(), s1, null, null, _now);
            _g.SwingResolved(s1, _now);
            Assert.Equal("FullAttack[6]:Finished", Show(Assert.Single(Frame())));
        }

        [Fact]
        public void Full_attack_that_never_ends_is_closed_after_a_while()
        {
            object command = new object(), wolf = new object(), s1 = new object();
            _g.SwingStarted(s1, command, wolf, FullAttackMode.Total, _now);
            _g.Damage("6", new object(), s1, null, null, _now);
            _g.SwingResolved(s1, _now);
            Assert.Empty(Frame(1f));
            Assert.Equal("FullAttack[6]:Timeout", Show(Assert.Single(Frame(2.5f))));
        }

        [Fact]
        public void Each_mode_speaks_every_attack_and_no_total()
        {
            object command = new object(), wolf = new object();
            object s1 = new object(), s2 = new object();
            _g.SwingStarted(s1, command, wolf, FullAttackMode.Each, _now);
            _g.Damage("7", new object(), s1, null, null, _now);
            _g.SwingResolved(s1, _now);
            Assert.Equal("Swing[7]:Finished", Show(Assert.Single(Frame())));
            _g.SwingStarted(s2, command, wolf, FullAttackMode.Each, _now);
            _g.Damage("5", new object(), s2, null, null, _now);
            _g.SwingResolved(s2, _now);
            _g.CommandEnded(command);
            Assert.Equal("Swing[5]:Finished", Show(Assert.Single(Frame())));
            Assert.Empty(Frame(5f));
        }

        [Fact]
        public void Each_then_total_gives_the_death_to_the_attack_and_marks_the_total()
        {
            object command = new object(), wolf = new object();
            object s1 = new object(), s2 = new object(), blow = new object();
            _g.SwingStarted(s1, command, wolf, FullAttackMode.EachThenTotal, _now);
            _g.Damage("7", new object(), s1, null, null, _now);
            _g.SwingResolved(s1, _now);
            Assert.Equal("Swing[7]:Finished", Show(Assert.Single(Frame())));
            _g.SwingStarted(s2, command, wolf, FullAttackMode.EachThenTotal, _now);
            _g.Damage("5", blow, s2, null, null, _now);
            _g.SwingResolved(s2, _now);
            _g.Life("dies", wolf, blow, true, _now);
            var closed = Frame();
            Assert.Equal(2, closed.Count);
            Assert.Equal(ActionKind.FullAttack, closed[1].Kind); // the total comes after the last attack
            var total = closed.Single(c => c.Kind == ActionKind.FullAttack);
            var single = closed.Single(c => c.Kind == ActionKind.Swing);
            Assert.True(total.AfterEach);
            Assert.Equal("FullAttack[7,5]:TargetDown", Show(total));
            Assert.Equal("Swing[5]+dies:Finished", Show(single));
        }

        [Fact]
        public void Cast_collects_targets_resolved_on_different_frames()
        {
            // Burning Hands on three: each target its own frame, the cast finished 0.33 s after it began.
            object cast = new object(), b = new object(), blowB = new object();
            _g.CastStarted(cast, _now);
            Assert.True(_g.CastOpen(cast));
            Frame(0.08f); _g.Damage("a9", new object(), null, cast, null, _now);
            Assert.Empty(Frame(0.08f)); _g.Damage("b9", blowB, null, cast, null, _now);
            _g.Life("b dies", b, blowB, true, _now);
            Assert.Empty(Frame(0.12f)); _g.Damage("c4", new object(), null, cast, null, _now);
            Assert.Empty(Frame(0.05f));
            _g.CastEnded(cast);
            Assert.False(_g.CastOpen(cast));
            Assert.Equal("Cast[a9,b9,c4]+b dies:Finished", Show(Assert.Single(Frame())));
            Assert.Equal(0, _g.OpenCount);
        }

        [Fact]
        public void Cast_that_runs_long_is_spoken_in_parts()
        {
            object cast = new object();
            _g.CastStarted(cast, _now);
            _g.Damage("1", new object(), null, cast, null, _now);
            Assert.Empty(Frame(0.5f));
            Assert.Equal("Cast[1]:Timeout", Show(Assert.Single(Frame(0.6f))));
            _g.Damage("2", new object(), null, cast, null, _now); // a continuation
            _g.CastEnded(cast);
            Assert.Equal("Cast[2]:Finished", Show(Assert.Single(Frame())));
        }

        [Fact]
        public void Pause_emits_what_has_happened_so_far()
        {
            object cast = new object();
            _g.CastStarted(cast, _now);
            _g.Damage("1", new object(), null, cast, null, _now);
            Assert.Equal("Cast[1]:Paused", Show(Assert.Single(Frame(0.1f, paused: true))));
            Assert.Empty(Frame(13f, paused: true)); // the finish signal waits for the unpause
            _g.CastEnded(cast);
            Assert.Empty(Frame());
        }

        [Fact]
        public void A_lasting_effect_is_one_action_per_frame_and_never_held()
        {
            // A pit: the cast finished the frame the pit appeared; the fall damage comes much later,
            // still carrying the cast, and must not reopen it.
            object cast = new object();
            _g.CastStarted(cast, _now);
            _g.CastEnded(cast);
            Frame();
            Frame(8f);
            Assert.False(_g.CastOpen(cast));
            _g.Damage("fall7", new object(), null, null, cast, _now);
            _g.Damage("fall5", new object(), null, null, cast, _now);
            Assert.Equal("Tick[fall7,fall5]:Finished", Show(Assert.Single(Frame())));
            _g.Damage("fall3", new object(), null, null, cast, _now);
            Assert.Equal("Tick[fall3]:Finished", Show(Assert.Single(Frame())));
        }

        [Fact]
        public void Damage_with_nothing_behind_it_is_on_its_own()
        {
            _g.Damage("5", new object(), null, null, null, _now);
            _g.Damage("6", new object(), null, null, null, _now);
            var closed = Frame();
            Assert.Equal(new[] { "Simple[5]:Finished", "Simple[6]:Finished" }, closed.Select(Show).ToArray());
        }

        [Fact]
        public void A_life_change_with_no_cause_is_its_own_action_and_two_flips_in_a_frame_are_one()
        {
            object nenio = new object();
            _g.Life("dead", nenio, null, true, _now);
            _g.Life("conscious", nenio, null, false, _now); // Death's Door, out of combat
            var only = Assert.Single(Frame());
            Assert.Equal("Simple[]+dead:Finished", Show(only));
        }

        [Fact]
        public void A_stale_cause_does_not_attach()
        {
            // The damage's action was emitted frames ago; the grouper no longer knows its id.
            object swing = new object(), wolf = new object(), blow = new object();
            _g.SwingStarted(swing, null, wolf, FullAttackMode.Total, _now);
            _g.Damage("8", blow, swing, null, null, _now);
            _g.SwingResolved(swing, _now);
            Frame();
            _g.Life("gets up", wolf, blow, false, _now);
            Assert.Equal("Simple[]+gets up:Finished", Show(Assert.Single(Frame())));
        }

        [Fact]
        public void Another_attackers_kill_ends_my_total_on_that_target()
        {
            object mine = new object(), wolf = new object(), s1 = new object();
            _g.SwingStarted(s1, mine, wolf, FullAttackMode.Total, _now);
            _g.Damage("7", new object(), s1, null, null, _now);
            _g.SwingResolved(s1, _now);
            Frame();
            object other = new object(), blow = new object();
            _g.SwingStarted(other, null, wolf, FullAttackMode.Total, _now);
            _g.Damage("9", blow, other, null, null, _now);
            _g.SwingResolved(other, _now);
            _g.Life("dies", wolf, blow, true, _now);
            var closed = Frame().Select(Show).ToArray();
            Assert.Equal(new[] { "FullAttack[7]:TargetDown", "Swing[9]+dies:Finished" }, closed);
        }
    }
}
