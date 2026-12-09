namespace Capataz.Core.Jobs;

/// <summary>Rough token count from characters; good enough to decide whether a prompt fits a context window.</summary>
public static class TokenEstimator
{
    public static int Estimate(string? text, double charsPerToken)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        var perToken = charsPerToken > 0 ? charsPerToken : 3.5;
        return (int)Math.Ceiling(text.Length / perToken);
    }

    /// <summary>Everything that goes into the first prompt of a job, plus the fixed overhead of the instructions.</summary>
    public static int ForJob(string prompt, string? conversation, string? issues, int repoMapChars, ContextRoutingOptions o)
    {
        var perToken = o.CharsPerToken > 0 ? o.CharsPerToken : 3.5;
        var chars = (long)(prompt?.Length ?? 0) + (conversation?.Length ?? 0) + (issues?.Length ?? 0)
            + Math.Max(0, repoMapChars) + Math.Max(0, o.PromptOverheadChars);
        return (int)Math.Min(int.MaxValue, (long)Math.Ceiling(chars / perToken));
    }
}
