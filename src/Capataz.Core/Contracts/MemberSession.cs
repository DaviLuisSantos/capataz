namespace Capataz.Core.Contracts;

public sealed record MemberSession(string MemberId, string Worker, string SessionId, string Status, DateTimeOffset LastActiveAt);
