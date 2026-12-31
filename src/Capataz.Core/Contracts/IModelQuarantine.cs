namespace Capataz.Core.Contracts;

/// <summary>Models left out for hours because their provider no longer serves them; kept across restarts.</summary>
public interface IModelQuarantine
{
    bool IsQuarantined(string provider, string model, DateTimeOffset now);
    void Quarantine(string provider, string model, TimeSpan duration, string reason, DateTimeOffset now);
    void Clear(string provider, string model);

    /// <summary>The models that are out at <paramref name="now"/>.</summary>
    IReadOnlyList<QuarantinedModel> Active(DateTimeOffset now) => [];
}

public sealed record QuarantinedModel(string Provider, string Model, DateTimeOffset Until, string Reason);
