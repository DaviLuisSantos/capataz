namespace Capataz.Core.Contracts;

public sealed record CreatePullRequestRequest(string? Title = null, string? Body = null, string? Base = null, bool Draft = false);

/// <param name="Status">One of <see cref="PullRequestStatuses"/>.</param>
public sealed record PullRequestResponse(string Status, int? Number, string? Url, string? Branch, string? Message);

public static class PullRequestStatuses
{
    public const string Opened = "opened";
    public const string Updated = "updated";
    public const string NotFound = "notFound";
    public const string NotFinished = "notFinished";
    public const string NoIntegration = "noIntegration";
    public const string Failed = "failed";
}

/// <param name="Status">paused, requested, notFound or notRunning.</param>
public sealed record PauseResponse(string Status);
