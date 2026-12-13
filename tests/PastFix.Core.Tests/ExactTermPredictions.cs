using Xunit.Abstractions;

namespace PastFix.Core.Tests;

/// <summary>
/// The predictions P1 to P7, written down before the exact-term questions were first searched. Each is printed as
/// confirmed or not. A prediction that turns out wrong is a finding, so none of them fails the test.
/// </summary>
public static class ExactTermPredictions
{
    public static void Write(
        ITestOutputHelper output,
        Method<ExactTermQuestion> keyword,
        Method<ExactTermQuestion> embeddings,
        Method<ExactTermQuestion> hybrid)
    {
        var count = keyword.Outcomes.Count;
        int? K(int i) => keyword.Outcomes[i].Rank;
        int? E(int i) => embeddings.Outcomes[i].Rank;
        int? H(int i) => hybrid.Outcomes[i].Rank;
        ExactTermQuestion Q(int i) => keyword.Outcomes[i].Question;
        int Find(string question) => keyword.Outcomes.FindIndex(o => o.Question.Question == question);
        static bool Missed(int? rank) => !(rank <= 3);

        // Every bare term other than a ticket ID is in exactly one document (checked when the questions were added).
        var bare = Enumerable.Range(0, count).Where(i => Q(i).IsGated && Q(i).Style == TermStyle.Bare).ToList();
        var sentence = Enumerable.Range(0, count).Where(i => Q(i).IsGated && Q(i).Style == TermStyle.Sentence).ToList();
        var ticketIds = Enumerable.Range(0, count).Where(i => !Q(i).IsGated).ToList();
        var gated = bare.Concat(sentence).ToList();

        output.WriteLine("Predictions, written before the first run");

        Report("P1", "keyword ranks every bare single-document term first",
            bare.All(i => K(i) == 1),
            Exceptions(bare.Where(i => K(i) != 1), K));

        Report("P2", "hybrid ranks the bare terms the same as keyword",
            bare.All(i => H(i) == K(i)),
            Exceptions(bare.Where(i => H(i) != K(i)), H));

        var (code5, code57) = (Find("0x80070005"), Find("0x80070057"));
        var (aad76, aad79) = (Find("AADSTS50076"), Find("AADSTS50079"));
        Report("P3", "embeddings only misses rank 1 on at least one of each pair (0x8007..., AADSTS...)",
            (E(code5) != 1 || E(code57) != 1) && (E(aad76) != 1 || E(aad79) != 1),
            $"0x80070005 {Show(E(code5))}, 0x80070057 {Show(E(code57))}, AADSTS50076 {Show(E(aad76))}, AADSTS50079 {Show(E(aad79))}");

        var spacedKb = Find("Why won't KB 5034441 install?");
        Report("P4", "keyword misses \"KB 5034441\" at rank 1",
            K(spacedKb) != 1,
            $"keyword {Show(K(spacedKb))}, embeddings only {Show(E(spacedKb))}, hybrid {Show(H(spacedKb))}");

        // Weakest: no other gated question has a worse keyword rank. A miss counts as the worst rank.
        var version = Find("Why is the tax software acting up since 26.3.1?");
        var worst = gated.Max(i => K(i) ?? int.MaxValue);
        Report("P5", "keyword is weakest on the version question",
            (K(version) ?? int.MaxValue) == worst,
            $"keyword rank {Show(K(version))}, worst gated keyword rank {(worst == int.MaxValue ? "-" : worst)}");

        // A miss is outside the top 3, as in the gate.
        var bareTicketId = ticketIds.Single(i => Q(i).Style == TermStyle.Bare);
        Report("P6", "all three methods miss both ticket IDs; bare ID gets no keyword results; hybrid = embeddings order",
            ticketIds.All(i => Missed(K(i)) && Missed(E(i)) && Missed(H(i)))
            && keyword.Outcomes[bareTicketId].Ids.Count == 0
            && hybrid.Outcomes[bareTicketId].Ids.SequenceEqual(embeddings.Outcomes[bareTicketId].Ids),
            string.Join(", ", ticketIds.Select(i => $"{Q(i).Expected} {Show(K(i))}/{Show(E(i))}/{Show(H(i))}")) +
            $"; keyword results for the bare ID: {keyword.Outcomes[bareTicketId].Ids.Count}");

        // Differs from both: hybrid's rank is neither the keyword rank nor the embeddings-only rank.
        int DiffersFromBoth(List<int> questions) => questions.Count(i => H(i) != K(i) && H(i) != E(i));
        Report("P7", "hybrid differs from both other methods most on terms in sentences",
            DiffersFromBoth(sentence) > DiffersFromBoth(bare),
            $"in a sentence {DiffersFromBoth(sentence)}/{sentence.Count}, bare {DiffersFromBoth(bare)}/{bare.Count}");

        output.WriteLine("");

        void Report(string id, string prediction, bool confirmed, string? detail = null) =>
            output.WriteLine(
                $"{id}  {(confirmed ? "CONFIRMED" : "NOT CONFIRMED"),-13}  {prediction}" +
                (detail is null ? "" : $"  ({detail})"));

        string? Exceptions(IEnumerable<int> questions, Func<int, int?> rank)
        {
            var list = questions.Select(i => $"{Q(i).Question} {Show(rank(i))}").ToList();
            return list.Count == 0 ? null : "not first: " + string.Join(", ", list);
        }

        static string Show(int? rank) => rank?.ToString() ?? "-";
    }
}
