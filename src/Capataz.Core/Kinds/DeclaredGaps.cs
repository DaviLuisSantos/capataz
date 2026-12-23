namespace Capataz.Core.Kinds;

/// <summary>What the models are told of information nobody gave: a text that says it is missing is right.</summary>
internal static class DeclaredGaps
{
    /// <summary>For who reviews a delivery.</summary>
    public const string ReviewRule = "A gap the text declares (\"to be confirmed\", \"not informed\") is honest: it passes every criterion, it is not a placeholder, and no finding asks to hide or fill it.";

    /// <summary>For who repairs one.</summary>
    public const string RepairRule = "What nobody gave stays declared as missing in the text, whatever a finding says: never make it up, and never hide that it is missing.";
}
