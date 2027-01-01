namespace Capataz.Core.Contracts;

/// <summary>A provider that received content of the job. <paramref name="Model"/>: null = the provider's own default.</summary>
public sealed record DataSent(string Provider, string? Model = null);
