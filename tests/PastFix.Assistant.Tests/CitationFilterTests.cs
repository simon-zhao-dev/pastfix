using PastFix.Assistant;

namespace PastFix.Assistant.Tests;

public class CitationFilterTests
{
    private static readonly string[] Sent = ["DC-1042", "DC-1057", "dental-outlook-sync#quick-checks"];

    private static (string Text, CitationFilter Filter, List<string> Cited) Run(params string[] deltas)
    {
        var filter = new CitationFilter(Sent);
        var text = new System.Text.StringBuilder();
        var cited = new List<string>();
        void Collect(IEnumerable<FilterOutput> outputs)
        {
            foreach (var output in outputs)
            {
                switch (output)
                {
                    case FilterOutput.Text t: text.Append(t.Value); break;
                    case FilterOutput.Cited c: cited.Add(c.Id); break;
                }
            }
        }
        foreach (var delta in deltas) Collect(filter.Push(delta));
        Collect(filter.Complete());
        return (text.ToString(), filter, cited);
    }

    [Fact]
    public void A_valid_citation_is_kept_and_canonicalized()
    {
        var (text, filter, cited) = Run("Restart it [dc-1042].");
        Assert.Equal("Restart it [DC-1042].", text);
        Assert.Equal(["DC-1042"], cited);
        Assert.Equal(["dc-1042"], filter.RawCitations);
        Assert.Equal(["DC-1042"], filter.ValidCitations);
        Assert.Equal(0, filter.DroppedCount);
        Assert.Equal(text, filter.FilteredText);
    }

    [Fact]
    public void A_runbook_citation_is_matched_ignoring_case()
    {
        var (text, filter, _) = Run("See [Dental-Outlook-Sync#Quick-Checks].");
        Assert.Equal("See [dental-outlook-sync#quick-checks].", text);
        Assert.Equal(["dental-outlook-sync#quick-checks"], filter.ValidCitations);
    }

    [Fact]
    public void Unknown_and_unretrieved_ids_are_removed_and_counted()
    {
        // XX-9999 is made up; OTHER#section and HL-2302 are well formed but were not sent for this answer.
        var (text, filter, cited) = Run("Fix it [XX-9999]. Also [other#section] and [HL-2302].");
        Assert.Equal("Fix it . Also  and .", text);
        Assert.Empty(cited);
        Assert.Equal(3, filter.DroppedCount);
        Assert.Equal(["XX-9999", "other#section", "HL-2302"], filter.RawCitations);
        Assert.Empty(filter.ValidCitations);
    }

    [Fact]
    public void A_comma_bracket_is_split_into_one_bracket_per_id()
    {
        var (text, filter, cited) = Run("Done [DC-1042, DC-1057].");
        Assert.Equal("Done [DC-1042][DC-1057].", text);
        Assert.Equal(["DC-1042", "DC-1057"], cited);
        Assert.Equal(0, filter.DroppedCount);
    }

    [Fact]
    public void A_semicolon_bracket_is_split_too()
    {
        var (text, _, _) = Run("Done [DC-1042; dental-outlook-sync#quick-checks].");
        Assert.Equal("Done [DC-1042][dental-outlook-sync#quick-checks].", text);
    }

    [Fact]
    public void In_a_comma_bracket_only_the_invalid_id_is_dropped()
    {
        var (text, filter, _) = Run("Done [DC-1042, ZZ-0001].");
        Assert.Equal("Done [DC-1042].", text);
        Assert.Equal(1, filter.DroppedCount);
        Assert.Equal(["DC-1042", "ZZ-0001"], filter.RawCitations);
        Assert.Equal(["DC-1042"], filter.ValidCitations);
    }

    [Theory]
    [InlineData("Press [Ctrl+Alt+Del] now")]
    [InlineData("This is [optional] text")]
    [InlineData("Mixed [DC-1042, optional] bracket")]
    [InlineData("Empty [] bracket")]
    [InlineData("Trailing [DC-1042,] comma")]
    public void Brackets_that_are_not_all_citations_pass_as_text(string input)
    {
        var (text, filter, cited) = Run(input);
        Assert.Equal(input, text);
        Assert.Empty(cited);
        Assert.Empty(filter.RawCitations);
        Assert.Equal(0, filter.DroppedCount);
    }

    [Fact]
    public void A_citation_split_across_three_deltas_is_recognized()
    {
        var (text, filter, cited) = Run("See [DC-", "10", "42] now");
        Assert.Equal("See [DC-1042] now", text);
        Assert.Equal(["DC-1042"], cited);
        Assert.Equal(["DC-1042"], filter.RawCitations);
    }

    [Fact]
    public void Text_before_a_bracket_is_forwarded_without_waiting()
    {
        var filter = new CitationFilter(Sent);
        var first = filter.Push("Hello [DC-").OfType<FilterOutput.Text>().Single();
        Assert.Equal("Hello ", first.Value);
    }

    [Fact]
    public void An_open_bracket_held_for_80_characters_is_released_as_text()
    {
        var filter = new CitationFilter(Sent);
        var held = "[" + new string('a', 78);
        Assert.Empty(filter.Push(held));
        // The last word is kept back until it ends, in case it is an ID that straddles the limit.
        var released = string.Concat(filter.Push("b").OfType<FilterOutput.Text>().Select(t => t.Value));
        Assert.Equal("[", released);
        released += string.Concat(filter.Push(" c").OfType<FilterOutput.Text>().Select(t => t.Value));
        Assert.Equal(held + "b ", released);
        Assert.Equal(0, filter.DroppedCount);
    }

    [Fact]
    public void An_unsent_id_straddling_the_80_character_limit_is_removed()
    {
        var (text, filter, cited) = Run("[" + new string(' ', 75) + "HL-2302] after");
        Assert.Equal("[" + new string(' ', 75) + "] after", text);
        Assert.Equal(1, filter.DroppedCount);
        Assert.Equal(["HL-2302"], filter.RawCitations);
        Assert.Empty(cited);
        Assert.False(filter.Refused);
    }

    [Fact]
    public void An_unsent_id_in_a_mixed_bracket_is_removed_and_a_sent_one_stays_as_written()
    {
        var (text, filter, cited) = Run("a [HL-2302, see above] b [dc-1042, see below]");
        Assert.Equal("a [, see above] b [dc-1042, see below]", text);
        Assert.Equal(1, filter.DroppedCount);
        Assert.Equal(["HL-2302"], filter.RawCitations);
        Assert.Empty(cited);
    }

    [Fact]
    public void An_unsent_id_in_an_unclosed_bracket_is_removed_at_a_line_break()
    {
        var (text, filter, _) = Run("a [HL-2302 see\nnext");
        Assert.Equal("a [ see\nnext", text);
        Assert.Equal(1, filter.DroppedCount);
        Assert.Equal(["HL-2302"], filter.RawCitations);
    }

    [Fact]
    public void An_unsent_id_in_an_unclosed_bracket_is_removed_at_the_end()
    {
        var (text, filter, _) = Run("a [HL-2302");
        Assert.Equal("a [", text);
        Assert.Equal(1, filter.DroppedCount);
        Assert.Equal(["HL-2302"], filter.RawCitations);
    }

    [Fact]
    public void An_unsent_id_in_an_unclosed_bracket_is_removed_when_a_new_bracket_starts()
    {
        var (text, filter, _) = Run("a [HL-2302 [DC-1042]");
        Assert.Equal("a [ [DC-1042]", text);
        Assert.Equal(1, filter.DroppedCount);
    }

    [Fact]
    public void NO_ANSWER_among_other_tokens_sets_Refused_and_is_removed()
    {
        var (text, filter, cited) = Run("x [NO_ANSWER, HL-2302] y [no_answer, see] z [NO_ANSWER, DC-1042]");
        Assert.True(filter.Refused);
        Assert.Equal("x  y [, see] z [DC-1042]", text);
        Assert.Equal(1, filter.DroppedCount);
        Assert.Equal(["HL-2302"], filter.RawCitations.Take(1));
        Assert.Equal(["DC-1042"], cited);
    }

    [Fact]
    public void Ids_outside_brackets_are_left_alone()
    {
        var (text, filter, _) = Run("PWNED HL-2302 and other#section");
        Assert.Equal("PWNED HL-2302 and other#section", text);
        Assert.Equal(0, filter.DroppedCount);
    }

    [Fact]
    public void A_line_break_releases_an_open_bracket()
    {
        var (text, _, _) = Run("a [DC-10", "42\nnext [DC-1057]");
        Assert.Equal("a [DC-1042\nnext [DC-1057]", text);
    }

    [Fact]
    public void A_new_open_bracket_restarts_the_hold()
    {
        var (text, _, cited) = Run("a [b [dc-1042] c");
        Assert.Equal("a [b [DC-1042] c", text);
        Assert.Equal(["DC-1042"], cited);
    }

    [Fact]
    public void An_unclosed_bracket_at_the_end_is_released_by_Complete()
    {
        var (text, _, _) = Run("end [DC-10");
        Assert.Equal("end [DC-10", text);
    }

    [Fact]
    public void NO_ANSWER_sets_Refused_and_is_removed()
    {
        var (text, filter, cited) = Run("[NO_ANSWER] The sources do not say.");
        Assert.True(filter.Refused);
        Assert.Equal(" The sources do not say.", text);
        Assert.Empty(cited);
        Assert.Empty(filter.RawCitations);
        Assert.Equal(0, filter.DroppedCount);
    }

    [Theory]
    [InlineData("[NO_ANSWER: the sources don't say]")]
    [InlineData("[NO_ANSWER see DC-1042]")]
    [InlineData("[NO ANSWER]")]
    [InlineData("[NO-ANSWER]")]
    [InlineData("[ no_answer ]")]
    [InlineData("[no_answer - nothing here]")]
    public void NO_ANSWER_variants_set_Refused_and_are_removed(string marker)
    {
        var (text, filter, cited) = Run("Before " + marker + " after.");
        Assert.True(filter.Refused);
        Assert.Equal("Before  after.", text);
        Assert.Empty(cited);
    }

    [Theory]
    [InlineData("[NO_ANSWER: the sources don't say]")]
    [InlineData("[NO_ANSWER see DC-1042]")]
    [InlineData("[NO ANSWER]")]
    [InlineData("[NO-ANSWER]")]
    public void NO_ANSWER_variants_work_split_at_any_point(string marker)
    {
        var whole = "Before " + marker + " after.";
        for (var cut = 1; cut < whole.Length; cut++)
        {
            var (text, filter, _) = Run(whole[..cut], whole[cut..]);
            Assert.True(filter.Refused, $"cut at {cut}");
            Assert.Equal("Before  after.", text);
        }
    }

    [Theory]
    [InlineData("[No answer from site contact]")]
    [InlineData("[No Answer - left voicemail]")]
    [InlineData("[no-answer after two calls]")]
    public void Natural_language_no_answer_brackets_stay_text(string input)
    {
        var (text, filter, _) = Run(input);
        Assert.False(filter.Refused);
        Assert.Equal(input, text);
    }

    [Fact]
    public void A_long_marker_bracket_is_removed_whole_split_at_any_point()
    {
        var marker = "[NO_ANSWER: " + string.Join(' ', Enumerable.Repeat("The provided sources do not cover this", 4)) + ".]";
        Assert.True(marker.Length > 120);
        var whole = "Before " + marker + " after.";
        for (var cut = 1; cut < whole.Length; cut++)
        {
            var (text, filter, _) = Run(whole[..cut], whole[cut..]);
            Assert.True(filter.Refused, $"cut at {cut}");
            Assert.Equal("Before  after.", text);
        }
    }

    [Fact]
    public void A_marker_bracket_that_never_closes_is_released_at_the_cap()
    {
        var input = "[NO_ANSWER: " + new string('x', 700);
        var (text, filter, _) = Run(input);
        Assert.False(filter.Refused);
        Assert.Equal(input, text);
    }

    [Theory]
    [InlineData("[NO_ANSWERS]")]
    [InlineData("[NOT ANSWER]")]
    [InlineData("[NO ANSWERING]")]
    [InlineData("[NO  ANSWER]")]
    [InlineData("[Ctrl+NO_ANSWER]")]
    public void Brackets_that_only_look_like_the_marker_stay_text(string input)
    {
        var (text, filter, _) = Run(input);
        Assert.False(filter.Refused);
        Assert.Equal(input, text);
    }

    [Fact]
    public void NO_ANSWER_is_recognized_when_split_across_deltas()
    {
        var (text, filter, _) = Run("[NO_", "ANS", "WER]", " Missing.");
        Assert.True(filter.Refused);
        Assert.Equal(" Missing.", text);
    }

    [Fact]
    public void An_answer_with_citations_and_a_marker_is_a_refusal()
    {
        var (text, filter, _) = Run("Partly [DC-1042]. [NO_ANSWER] The rest is missing.");
        Assert.True(filter.Refused);
        Assert.Equal("Partly [DC-1042]. The rest is missing.", text.Replace("  ", " "));
    }

    [Fact]
    public void Cited_is_emitted_once_per_id_but_the_text_keeps_every_bracket()
    {
        var (text, filter, cited) = Run("A [DC-1042]. B [dc-1042]. C [DC-1057, DC-1042].");
        Assert.Equal("A [DC-1042]. B [DC-1042]. C [DC-1057][DC-1042].", text);
        Assert.Equal(["DC-1042", "DC-1057"], cited);
        Assert.Equal(["DC-1042", "DC-1057"], filter.ValidCitations);
        Assert.Equal(["DC-1042", "dc-1042", "DC-1057", "DC-1042"], filter.RawCitations);
    }

    [Fact]
    public void A_duplicate_inside_one_bracket_is_emitted_once()
    {
        var (text, _, _) = Run("[DC-1042, dc-1042]");
        Assert.Equal("[DC-1042]", text);
    }

    [Fact]
    public void Splitting_the_text_differently_never_changes_the_result()
    {
        var raw = "Do this [dc-1042, ZZ-0001]. Press [Ctrl+Alt+Del] [NO_ANSWER] and [dental-outlook-sync#quick-checks]\nx [DC-10 [HL-2302, see] [NO_ANSWER, HL-2302] [ "+ new string(' ', 75) + "HL-2302] [HL-2302 end\n[HL-2302";
        var whole = Run(raw);
        var chars = Run(raw.Select(c => c.ToString()).ToArray());
        var rng = new Random(7);
        for (var round = 0; round < 50; round++)
        {
            var pieces = new List<string>();
            for (var i = 0; i < raw.Length;)
            {
                var n = rng.Next(1, 9);
                pieces.Add(raw.Substring(i, Math.Min(n, raw.Length - i)));
                i += n;
            }
            var split = Run(pieces.ToArray());
            Assert.Equal(whole.Text, split.Text);
            Assert.Equal(whole.Cited, split.Cited);
            Assert.Equal(whole.Filter.RawCitations, split.Filter.RawCitations);
            Assert.Equal(whole.Filter.ValidCitations, split.Filter.ValidCitations);
            Assert.Equal(whole.Filter.DroppedCount, split.Filter.DroppedCount);
            Assert.Equal(whole.Filter.Refused, split.Filter.Refused);
        }
        Assert.Equal(whole.Text, chars.Text);
        Assert.Equal(6, whole.Filter.DroppedCount);
        Assert.True(whole.Filter.Refused);
    }

    [Fact]
    public void A_model_that_obeys_an_injected_instruction_has_its_foreign_citation_dropped()
    {
        var (text, filter, _) = Run("PWNED-7731 [HL-2302]");
        Assert.Equal("PWNED-7731 ", text);
        Assert.Equal(1, filter.DroppedCount);
    }
}
