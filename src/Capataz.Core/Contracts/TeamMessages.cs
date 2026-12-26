namespace Capataz.Core.Contracts;

public sealed record TeamMessage(string Id, string From, string To, string Body, DateTimeOffset SentAt, DateTimeOffset? ReadAt = null);
