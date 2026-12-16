using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using WrathAccess.Events.Grouping;
using Xunit;

namespace WrathAccess.Tests
{
    public class OutlineTests
    {
        private static string Clean(string s) => Regex.Replace(Regex.Replace(s, "<[^>]+>", ""), @"\s+", " ").Trim();

        private static string Show(IEnumerable<OutlineLine> lines, string pad = "")
            => string.Concat(lines.Select(l => pad + l.Text + "\n" + Show(l.Children, pad + "- ")));

        [Fact]
        public void Bold_headings_hold_the_modifiers_of_their_block()
        {
            const string text = "Attack result: 22 (roll: 9 + modifiers: 13)\nTarget's Armor Class: 12\nResult: hit\n\n"
                + "<b>Attack Bonus: +13</b>\nBase Attack Bonus: <color=#004604>+6</color>\nDexterity: <color=#004604>+4</color>\n\n"
                + "<b>Armor Class: 12 (Flat-footed)</b>\nBase value: 10\n";
            Assert.Equal("Attack result: 22 (roll: 9 + modifiers: 13)\nTarget's Armor Class: 12\nResult: hit\n"
                + "Attack Bonus: +13\n- Base Attack Bonus: +6\n- Dexterity: +4\n"
                + "Armor Class: 12 (Flat-footed)\n- Base value: 10\n", Show(Outline.Parse(text, Clean)));
        }

        [Fact]
        public void Indented_lines_go_under_what_they_explain()
        {
            const string text = "Damage result: <b>11</b>\n\n<b>14 (×0.8) = 11</b>\n\n1d10 + 10 = <b>14</b> Slashing \n"
                + "    Source: Masterwork Bardiche\n    1d10\n        Roll result: 4\n    +10\n        Strength: <color=#004604>+4</color>\n"
                + "\n<b> (×0.8)</b>: Difficulty (Damage to party)";
            Assert.Equal("Damage result: 11\n14 (×0.8) = 11\n1d10 + 10 = 14 Slashing\n- Source: Masterwork Bardiche\n"
                + "- 1d10\n- - Roll result: 4\n- +10\n- - Strength: +4\n(×0.8): Difficulty (Damage to party)\n", Show(Outline.Parse(text, Clean)));
        }

        [Fact]
        public void A_stray_space_is_not_a_level()
        {
            const string text = "1d3 (×0.5) = <b>1</b> Divine \n    1d3\n        Roll result: 3\n     (×0.5): Saving throw\n";
            Assert.Equal("1d3 (×0.5) = 1 Divine\n- 1d3\n- - Roll result: 3\n- (×0.5): Saving throw\n", Show(Outline.Parse(text, Clean)));
        }

        private static string Gathered(string text)
        {
            var lines = Outline.Parse(text, Clean);
            Outline.Gather(lines);
            return Show(lines);
        }

        [Fact]
        public void Each_sum_opens_up_to_its_own_modifiers()
        {
            Assert.Equal("Attack number: 2 out of 2\nAttack result: 14 (roll: 8 + modifiers: 6)\n- Base Attack Bonus: +1\n- Strength: +4\n"
                + "Target's Armor Class: 21 (Flat-footed)\n- Base value: 10\n- Size: -1\nResult: miss\n",
                Gathered("Attack number: 2 out of 2\nAttack result: 14 (roll: 8 + modifiers: 6)\nTarget's Armor Class: 21\nResult: miss\n\n"
                    + "<b>Attack Bonus: +6</b>\nBase Attack Bonus: +1\nStrength: +4\n\n<b>Armor Class: 21 (Flat-footed)</b>\nBase value: 10\nSize: -1\n"));
        }

        [Fact]
        public void A_penalty_finds_its_roll_and_a_save_its_bonus()
        {
            Assert.Equal("Attack result: 7 (roll: 8 + modifiers: -1)\n- Strength: -1\n",
                Gathered("Attack result: 7 (roll: 8 + modifiers: -1)\n\n<b>Attack Bonus: -1</b>\nStrength: -1"));
            Assert.Equal("Effect: Dominate Person\nSaving throw result: 22 (roll 13 + modifiers: 9)\n- Class bonus: 5\nDifficulty (DC): 21\nResult: success\n",
                Gathered("Effect: <b>Dominate Person</b>\nSaving throw result: 22 (roll 13 + modifiers: 9)\nDifficulty (DC): 21\nResult: success\n\n<b>Will: +9</b>\nClass bonus: 5"));
        }

        [Fact]
        public void The_bonus_belongs_to_the_attack_not_to_the_roll_confirming_a_critical()
            => Assert.Equal("Attack result: 33 (roll: 20 + modifiers: 13)\n- Strength: +4\nConfirmation: 18 (roll: 5 + modifiers: 13)\n",
                Gathered("Attack result: 33 (roll: 20 + modifiers: 13)\nConfirmation: 18 (roll: 5 + modifiers: 13)\n\n<b>Attack Bonus: +13</b>\nStrength: +4"));

        [Fact]
        public void An_explanation_of_nothing_above_it_stays_where_it_was()
            => Assert.Equal("Result: hit\nAttack Bonus: +6\n- Strength: +4\n", Gathered("Result: hit\n\n<b>Attack Bonus: +6</b>\nStrength: +4"));

        [Fact]
        public void Damage_is_one_line_or_a_sum_of_several()
        {
            var one = Outline.Parse("Damage result: <b>6</b>\n\n1d8 + 5 = <b>6</b> Slashing \n    Source: Radiance", Clean);
            Outline.Nest(one);
            Assert.Equal("Damage result: 1d8 + 5 = 6 Slashing\n- Source: Radiance\n", Show(one));
            var two = Outline.Parse("Damage result: <b>9</b>\n\n<b>4 + 5 = 9</b>\n\n1d4 = <b>4</b> Slashing\n\n1d6 = <b>5</b> Fire", Clean);
            Outline.Nest(two);
            Assert.Equal("Damage result: 9\n- 4 + 5 = 9\n- 1d4 = 4 Slashing\n- 1d6 = 5 Fire\n", Show(two));
        }

        [Fact]
        public void Nothing_gives_nothing()
        {
            Assert.Empty(Outline.Parse(null, Clean));
            Assert.Empty(Outline.Parse("\n\n", Clean));
        }
    }
}
