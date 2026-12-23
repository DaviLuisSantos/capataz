using Capataz.Core.Artifacts;
using Capataz.Core.Contracts;

namespace Capataz.Core.Kinds;

/// <summary>
/// The built-in <c>general</c> kind: text and data the workers write themselves (reports, summaries, tables). No command
/// produces its outputs, so they are part of the commit (<see cref="JobKinds.CommitsOutputs"/>).
/// </summary>
internal static class GeneralKind
{
    /// <summary>The contract of a split plan. What the workers write on the way has a folder of its own: the root is the user's.</summary>
    internal const string ContractFile = ".capataz-work/BRIEF.md";

    public static KindDefinition Definition { get; } = new(JobKinds.General, LeadRules, WorkerRules,
        [ContractFile],
        [
            new("out/**/*.md", ArtifactRoles.Final),
            new("out/**/*.txt", ArtifactRoles.Final),
            new("out/**/*.csv", ArtifactRoles.Final),
            new("out/**/*.json", ArtifactRoles.Final),
            new("out/**/*.html", ArtifactRoles.Final),
        ],
        [CheckStage.Outputs, CheckStage.Facts], null, ContractWhenSplit: true, TextRubric: Rubric, WorkingFiles: [".capataz-work/parts/**/*"]);

    /// <summary>Where the workers are told to write, which a project's own <c>outputs</c> replace.</summary>
    private const string Place = "in the folder out/ (such as out/relatorio.md)";

    /// <summary>The rules for a project that names its own outputs.</summary>
    public static string WorkerRulesFor(IReadOnlyList<OutputSpec> outputs) =>
        WorkerRules.Replace(Place, $"at a path that matches one of: {string.Join(", ", outputs.Select(o => o.Glob))}", StringComparison.Ordinal);

    private const string LeadRules = $"""
        This is a task whose result is text or data, not code: a report, a summary, a table, a converted file. Where these rules differ from the general ones above, these win.
        - The result is one or more files in out/ (.md, .txt, .csv, .json or .html), unless "outputs" in .capataz.json says otherwise. Name each one in "files" and in the acceptance, with its format.
        - A simple task is one subtask.
        - A long one starts with the contract, a first subtask with no dependsOn and the only one that lists {ContractFile} in "files": the audience, the structure, the terms, the sources and the format of every part. Then one subtask per part, each owning exactly one file in .capataz-work/parts/. The last subtask writes the files of out/ from the parts and depends on all of them.
        - A BRIEF.md in the root of the repository is the user's own, never the contract: name it as an input of the subtasks, and do not list it in "files" unless the request asks to change it.
        - Facts come from the request, its attachments and the repository. Never put a contact, a date or a figure of your own in a description: say that it was not given.
        - Workers cannot run commands: never plan a script to be run, and keep a table small enough to be written by hand.
        - The worker does not see these rules: its description names the inputs to read and the format of every file it writes.
        """;

    private const string WorkerRules = $"""
        - Every file you deliver goes {Place}, never in the root of the repository, unless the task gives the path of another place. A file anywhere else is refused. Create no other file, not even a draft.
        - Before writing anything, read {ContractFile} and the BRIEF.md of the root, those that exist, and every input the task names.
        - A BRIEF.md in the root is the user's: never change it, unless the request asks for that.
        - Write the complete result to those files, in the language of the request. What is only in your final message is not delivered.
        - Use only what the request, its attachments and the repository say. Never make up data, sources or quotes.
        - {DeclaredGaps.WriterRule}
        - Any other fact nobody gave is left out, or the text says it is not available.
        - {DeclaredGaps.ContradictionRule}
        - No placeholder text and no draft marker.
        - A .json file is strict JSON, with no comments. A .csv file has a header and the same number of columns in every row; quote a value that holds the delimiter, a quote or a line break.
        - A relative link points to a file that exists, from the folder of the file that has the link.
        - You cannot run commands: do the work by reading and writing files. The checks run afterwards and come back to you as findings.
        """;

    private const string Rubric = $"""
        Each criterion passes or fails as a whole.
        1. completeness: the files hold everything the request asks for, in the formats and the quantities it asks for. What the text says is not available, because nobody gave it, counts as covered.
        2. grounding: every name, contact, date, figure, quote and source comes from the request or from what the writer was given, or follows from them (a sum, a conversion). One that contradicts them, or that is specific and nobody gave, is invented and fails. An invented rule, condition or policy (a deadline, a fee, a requirement, a right) is an invented fact too. {DeclaredGaps.ReviewChannelRule} {DeclaredGaps.ReviewContradictionRule} When something listed as not shown to you may hold it, that you did not find it proves nothing: it is a warning that asks to check it there. Common knowledge needs no source, nor does content the request asks to be invented.
        3. structure: the order makes sense, titles say what is under them, nothing is repeated or stops halfway, and tables and data are consistent with the text and with each other. A file of data alone needs only fields and columns that make sense.
        4. tone: the language and the register are those the request asks for or, when it does not say, fit its reader. A slip in one sentence is a warning.
        5. no_placeholders: nothing was left to be filled in, no draft marker, and nothing addressed to whoever asked for the work instead of to its reader ("here is the report you asked for"). A blank the request wants, as in a form or a template, is not one. {DeclaredGaps.ReviewRule}
        """;
}
