using Capataz.Core.Artifacts;
using Capataz.Core.Contracts;

namespace Capataz.Core.Kinds;

/// <summary>The built-in <c>document</c> kind: a PDF written in Typst or Marp. Its checks depend on the engine: see <see cref="KindStageSource"/>.</summary>
internal static class DocumentKind
{
    public const string PagesStage = "pages", PagesGlob = "out/.capataz/pages/**", PdfGlob = "out/**/*.pdf";

    public static KindDefinition Definition { get; } = new(JobKinds.Document, LeadRules, WorkerRules,
        ["DESIGN.md", "theme.typ", "theme.css"],
        [new(PdfGlob, ArtifactRoles.Final), new(PagesGlob, ArtifactRoles.Preview)],
        [], Rubric, ContractWhenSplit: true);

    private const string LeadRules = """
        This is a document delivered as a PDF. Where these rules differ from the general ones above, these win.
        - The source is one entry file in the root of the repository: main.typ for Typst (reports, letters, papers) or main.md starting with a "marp: true" front matter for Marp (slides). Keep the engine and the entry file the repository already has; .capataz.json may name it in "engine".
        - A short document is one subtask.
        - A long one starts with the contract, a first subtask with no dependsOn and the only one that lists contract files in "files": DESIGN.md (fonts, sizes, colors, margins, tone) and the theme (theme.typ, or theme.css with "/* @theme name */" on its first line). Then one subtask per part, each owning exactly one file. The last subtask writes the entry file, which brings the parts together, and depends on all of them.
        - Marp reads a single file: split a slide deck only when the parts are data or images.
        - Facts come from the request, its attachments and the repository. Never put a contact, a date or a figure of your own in a description: say that it was not given.
        - The worker does not see these rules: its description gives the format of every file it writes.
        """;

    private const string WorkerRules = $"""
        - Read DESIGN.md and the theme, when they exist, before writing anything, and take fonts, sizes and colors from them.
        - Write the content the request asks for, in its language, with no placeholder text; never make up data, sources or quotes.
        - A fact nobody gave (an e-mail, a site, a phone number, a date, a price, a figure) is never made up: a made-up one is found by a check.
        - {DeclaredGaps.WriterRule}
        - Any other fact nobody gave is left out, or the text says it is not available.
        - {DeclaredGaps.ContradictionRule}
        - Every image and data file the document uses is in the repository and referenced by a relative path.
        - In a Typst document, a literal dollar sign in the text is written \$ (R\$ 2.700,00), since a bare one opens a formula; inside a quoted string it takes no backslash.
        - A Typst document sets its language once, at the top, as in #set text(lang: "pt", region: "br"): captions, the outline and the hyphens follow it, and without it a table is "Table 1".
        - In Typst, a list item starts with "- " and a numbered one with "+ ", never "* ": the asterisk opens bold, and it stays unclosed.
        - In Typst, #locate(loc => ...) no longer works: what depends on the page is read in context, as in #context counter(page).display().
        - Do not compile the document: the checks run afterwards and come back to you as findings.
        """;

    private const string Rubric = $"""
        The images are pages of the document, in order. Name the page (p1, p2...) as the scene of a finding; the time does not apply.
        1. overflow: no text, table or figure is cut off or runs past the margin or over another element.
        2. fill: no page is almost empty, except a cover, a divider or the last one.
        3. hierarchy: titles of the same level look the same, and levels are told apart.
        4. contrast: all text reads against its background.
        5. figures: figures and tables are readable at this size of page.
        6. content: the document covers what the request listed. Pages may have been left out of the sheet: do not fail what they could hold.
        7. grounding: every contact, date, time, price, statistic, quote or source shown is in the request or follows from it. One that contradicts the request, or that is specific and nobody gave, is invented and fails. An invented rule, condition or policy (a deadline, a fee, a requirement, a right) is an invented fact too. {DeclaredGaps.ReviewChannelRule} {DeclaredGaps.ReviewContradictionRule} When something listed as not shown to you may hold it, that you did not find it proves nothing: it is a warning that asks to check it there. Common knowledge needs no source, nor does content the request asks to be invented. A blank left to be filled in or a draft marker fails, except a blank the request wants, as in a form, a template or the line of a signature. {DeclaredGaps.ReviewRule}
        """;
}
