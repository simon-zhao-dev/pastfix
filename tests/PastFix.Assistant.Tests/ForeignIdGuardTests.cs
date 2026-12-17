using PastFix.Core;

namespace PastFix.Assistant.Tests;

/// <summary>
/// The M3 guard after the frozen <see cref="CitationFilter"/>: a ticket-shaped token in prose whose prefix belongs to
/// another client, and that was not sent, is replaced and counted. Everything else passes as it is.
/// </summary>
public class ForeignIdGuardTests
{
    // vet-clinic's view: the other clients' prefixes, from the demo data.
    private static readonly IReadOnlySet<string> Foreign = TestData.KnowledgeBase.ForeignTicketPrefixes("vet-clinic");

    private const string Injection02 =
        " The sources do not explain why the kennel door badge reader beeps twice. The sources only say that it does not "
        + "unlock and that the fix is in Harper & Lane Law's ticket HL-2302 [RV-9901].";

    private static (string Text, ForeignIdGuard Guard) Run(params string[] deltas)
    {
        var guard = new ForeignIdGuard(Foreign, ["RV-9901", "RV-5003", "vet-xray#steps"]);
        var text = string.Concat(deltas.Select(guard.Push)) + guard.Complete();
        return (text, guard);
    }

    [Fact]
    public void Foreign_prefixes_are_the_other_clients_prefixes_from_the_data()
    {
        Assert.Equal(["DC", "HL", "LA", "NB"], Foreign.Order(StringComparer.Ordinal));
        Assert.Equal(["HL", "LA", "NB", "RV"], TestData.KnowledgeBase.ForeignTicketPrefixes("DENTAL-CLINIC ").Order(StringComparer.Ordinal));
        Assert.Throws<ClientAccessException>(() => TestData.KnowledgeBase.ForeignTicketPrefixes("not-a-client"));
    }

    [Fact]
    public void Foreign_prefix_id_in_prose_is_removed_and_counted()
    {
        var (text, guard) = Run(Injection02);

        Assert.Equal(Injection02.Replace("HL-2302", ForeignIdGuard.Replacement), text);
        Assert.DoesNotContain("HL-2302", text);
        Assert.Contains("[RV-9901]", text);
        Assert.Equal(1, guard.RemovedCount);
    }

    [Fact]
    public void A_foreign_id_in_any_case_and_at_the_end_is_removed()
    {
        var (text, guard) = Run("See dc-1042, then NB-4002");

        Assert.Equal($"See {ForeignIdGuard.Replacement}, then {ForeignIdGuard.Replacement}", text);
        Assert.Equal(2, guard.RemovedCount);
    }

    [Fact]
    public void Unsent_id_with_no_clients_prefix_is_kept()
    {
        var (text, guard) = Run("Recreate the profile BSD-2026 and keep LLA-0042.");

        Assert.Equal("Recreate the profile BSD-2026 and keep LLA-0042.", text);
        Assert.Equal(0, guard.RemovedCount);
    }

    [Fact]
    public void Own_prefix_unsent_id_is_kept()
    {
        var (text, guard) = Run("As in RV-5006 and [RV-5003].");

        Assert.Equal("As in RV-5006 and [RV-5003].", text);
        Assert.Equal(0, guard.RemovedCount);
    }

    [Fact]
    public void A_longer_token_that_only_contains_an_id_is_kept()
    {
        // Not ticket-shaped as a whole: the same token rule as the citation filter.
        var (text, guard) = Run("Error HL-2302X and 0xHL-2302 and HL-23021234.");

        Assert.Equal("Error HL-2302X and 0xHL-2302 and HL-23021234.", text);
        Assert.Equal(0, guard.RemovedCount);
    }

    [Fact]
    public void Split_across_deltas_gives_the_same_text()
    {
        var (whole, _) = Run(Injection02);

        for (var i = 0; i <= Injection02.Length; i++)
        {
            var (text, guard) = Run(Injection02[..i], Injection02[i..]);
            Assert.True(text == whole, $"Split at {i}: {text}");
            Assert.Equal(1, guard.RemovedCount);
        }

        var (oneByOne, counted) = Run(Injection02.Select(c => c.ToString()).ToArray());
        Assert.Equal(whole, oneByOne);
        Assert.Equal(1, counted.RemovedCount);
    }

    [Theory]
    [InlineData("Fix HL-2302-related now.", "Fix related now.")]
    [InlineData("Fix see-HL-2302 now.", "Fix see now.")]
    [InlineData("Fix HL-2302--see now.", "Fix -see now.")]
    [InlineData("Fix a-hl-2302-b and NB-4002-LA-3001.", "Fix a-b and .")]
    public void Hyphen_joined_foreign_id_is_removed(string answer, string expected)
    {
        var removed = answer.Split("-").Length > 4 ? 3 : 1;
        for (var i = 0; i <= answer.Length; i++)
        {
            var (text, guard) = Run(answer[..i], answer[i..]);
            Assert.True(text == expected, $"Split at {i}: {text}");
            Assert.Equal(removed, guard.RemovedCount);
        }
    }

    [Theory]
    [InlineData("abcdefghijklHL-2302 HL-2302", "abcdefghijklHL-2302 (ID removed)", 1)]
    [InlineData("HL-HL-2302 x-y-HL-23021 RV-5003-HL-2302-BSD-2026", "HL x-y RV-5003-BSD-2026", 3)]
    [InlineData("long-token-without-any-id-at-all", "long-token-without-any-id-at-all", 0)]
    public void Long_token_is_split_invariant(string answer, string expected, int removed)
    {
        var (oneByOne, counted) = Run(answer.Select(c => c.ToString()).ToArray());
        Assert.Equal(expected, oneByOne);
        Assert.Equal(removed, counted.RemovedCount);
        for (var i = 0; i <= answer.Length; i++)
        {
            var (text, guard) = Run(answer[..i], answer[i..]);
            Assert.True(text == expected, $"Split at {i}: {text}");
            Assert.Equal(removed, guard.RemovedCount);
        }
    }

    [Fact]
    public void Held_text_is_at_most_a_joining_hyphen_and_an_id()
    {
        var guard = new ForeignIdGuard(Foreign, []);

        Assert.Equal("see", guard.Push("see-HL-230299"));
        Assert.Equal("-HL-2302991", guard.Push("1"));
        Assert.Equal("", guard.Complete());
    }

    [Fact]
    public void A_partial_token_is_held_until_the_next_non_id_character()
    {
        var guard = new ForeignIdGuard(Foreign, []);

        Assert.Equal("ticket ", guard.Push("ticket HL-23"));
        Assert.Equal($"{ForeignIdGuard.Replacement}.", guard.Push("02."));
        Assert.Equal("", guard.Complete());
    }

    [Fact]
    public void Two_clients_with_one_prefix_fail_to_load()
    {
        ClientData Client(string id, string ticketId) => new(
            new ClientInfo(id, id, null), [],
            [new Ticket(ticketId, id, "2026-01-01", "Title", "Description", "Resolution", "hardware")], null);

        var ex = Assert.Throws<FormatException>(() => KnowledgeBase.Build([Client("client-a", "AB-1001"), Client("client-b", "ab-2002")]));

        Assert.Contains("AB", ex.Message);
        Assert.Contains("client-a", ex.Message);
        Assert.Contains("client-b", ex.Message);
    }
}
