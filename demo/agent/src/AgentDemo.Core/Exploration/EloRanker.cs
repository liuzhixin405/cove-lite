namespace AgentDemo.Core.Exploration;

/// <summary>Elo ratings for ideas, and the round-robin tournament that uses them (chapter 21, Co-Scientist ranking).</summary>
public static class EloRanker
{
    /// <summary>
    /// The ratings after one comparison. The expected score of A is <c>1 / (1 + 10^((ratingB - ratingA) / 400))</c>, the new rating of A is
    /// <c>ratingA + k * (scoreA - expectedA)</c>, and the new rating of B is <c>ratingB + k * ((1 - scoreA) - expectedB)</c> with
    /// <c>expectedB = 1 - expectedA</c>. Both results are rounded to 2 decimals (<c>Math.Round(value, 2, MidpointRounding.AwayFromZero)</c>).
    /// Example: <c>Update(1200, 1200, 1)</c> is <c>(1216, 1184)</c>; a draw (<c>0.5</c>) leaves two equal ratings unchanged.
    /// </summary>
    /// <param name="ratingA">Rating of idea A.</param>
    /// <param name="ratingB">Rating of idea B.</param>
    /// <param name="scoreA">1 when A won, 0.5 for a draw, 0 when B won; every value from 0 to 1 is accepted.</param>
    /// <param name="k">How far one comparison moves the ratings; must be greater than 0.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="scoreA"/> is outside 0 to 1 (or not a number), or <paramref name="k"/> is not greater than 0.</exception>
    public static (double NewA, double NewB) Update(double ratingA, double ratingB, double scoreA, double k = 32)
    {
        if (double.IsNaN(scoreA) || scoreA < 0 || scoreA > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(scoreA), scoreA, "scoreA must be between 0 and 1");
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(k, 0);

        var expectedA = 1 / (1 + Math.Pow(10, (ratingB - ratingA) / 400));
        var expectedB = 1 - expectedA;
        var newA = ratingA + k * (scoreA - expectedA);
        var newB = ratingB + k * ((1 - scoreA) - expectedB);
        return (Math.Round(newA, 2, MidpointRounding.AwayFromZero), Math.Round(newB, 2, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Compares every pair of ideas once and updates <see cref="Idea.Rating"/> of both with <see cref="Update"/> (K = 32), pair after pair.
    /// The ideas are put in the order of their <see cref="Idea.Id"/> (ordinal); the pairs are (first, second), (first, third) ... (second, third) ...;
    /// <c>compare(a, b)</c> is the score of <c>a</c>. Fewer than 2 ideas: nothing is compared. The given list is not changed.
    /// A cancelled token throws <see cref="OperationCanceledException"/> before the next comparison.
    /// </summary>
    public static async Task RunTournamentAsync(
        IReadOnlyList<Idea> ideas,
        Func<Idea, Idea, CancellationToken, Task<double>> compare,
        CancellationToken cancellationToken)
    {
        var ordered = ideas.OrderBy(idea => idea.Id, StringComparer.Ordinal).ToList();
        for (var first = 0; first < ordered.Count; first++)
        {
            for (var second = first + 1; second < ordered.Count; second++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var score = await compare(ordered[first], ordered[second], cancellationToken);
                var (newA, newB) = Update(ordered[first].Rating, ordered[second].Rating, score);
                ordered[first].Rating = newA;
                ordered[second].Rating = newB;
            }
        }
    }
}
