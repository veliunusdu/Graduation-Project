namespace HomeworkPlatform.Web.Models.Domain;

/// <summary>Points given for one criterion, copied from the rubric so later rubric edits never change a given grade.</summary>
public sealed record RubricScore(string Criterion, int Points, int MaxPoints)
{
    /// <summary>What the criteria of a rubric must add up to when an assignment is saved.</summary>
    public const int RequiredTotal = 100;

    /// <summary>The 0-100 grade. Rubrics saved before the total was required may add up to less or more, so it is scaled.</summary>
    public static int Grade(IReadOnlyCollection<RubricScore> scores) =>
        (int)Math.Round(100m * scores.Sum(score => score.Points) / scores.Sum(score => score.MaxPoints), MidpointRounding.AwayFromZero);
}
