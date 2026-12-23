namespace Capataz.Core.Kinds;

/// <summary>What the models are told of information nobody gave: a text that says it is missing is right.</summary>
public static class DeclaredGaps
{
    /// <summary>For who writes a delivery.</summary>
    public const string WriterRule = "A contact, address, time or channel nobody gave is declared missing right where the reader needs it (\"Contact: to be confirmed\", in the language of the text; never \"TBD\" or \"TODO\", which a check blocks), or left out when nobody would miss it. Never send the reader to a channel or place the sources do not mention (\"the official group\", \"the meeting\", \"the site\", \"talk to the team\").";

    /// <summary>For who writes from sources that disagree.</summary>
    public const string ContradictionRule = "When the sources contradict themselves (a date that does not fall on the weekday given, two values for the same thing), do not choose in silence: put a short note for the reader in the delivered document itself, at the point where it matters. Saying it only in your final message is not enough.";

    /// <summary>For the grounding criterion, about where the reader is sent.</summary>
    public const string ReviewChannelRule = "Sending the reader to a channel, place or person nobody gave is an invented fact and is blocking, even when it sounds generic.";

    /// <summary>For the grounding criterion, about sources that disagree.</summary>
    public const string ReviewContradictionRule = "A contradiction of the sources that the text keeps, or settles with no note to the reader, is at least a warning, and blocking when it changes what the reader would do. The note itself is honest: it fails no criterion, and it is neither a placeholder nor a draft marker (it passes no_placeholders).";

    /// <summary>For who reviews a delivery.</summary>
    public const string ReviewRule = "A gap the text declares (\"to be confirmed\", \"not informed\") is honest: it passes every criterion, it is not a placeholder, and no finding asks to hide or fill it.";

    /// <summary>For who repairs one.</summary>
    public const string RepairRule = "What nobody gave stays declared as missing in the text, whatever a finding says: never make it up, and never hide that it is missing.";
}
