using System.Collections.Frozen;
using System.Globalization;
using System.Text;

namespace Capataz.Core.Contracts;

/// <summary>
/// Takes the accents off Latin text, keeping its case. A table, not Unicode normalization: the binaries run with
/// invariant globalization, where <see cref="string.Normalize()"/> may leave an accented letter as it is.
/// </summary>
public static class AccentFolding
{
    // Each row is the plain letter followed by its accented forms (Latin-1, Extended-A and B, Extended Additional).
    // Letters that are not an accented form of another (ø, ł, đ, ß, æ) stay, as in the full-text indexes.
    private static readonly string[] Rows =
    [
        "AÀÁÂÃÄÅĀĂĄǍǞǠǺȀȂȦḀẠẢẤẦẨẪẬẮẰẲẴẶ",
        "aàáâãäåāăąǎǟǡǻȁȃȧḁạảấầẩẫậắằẳẵặ",
        "BḂḄḆ",
        "bḃḅḇ",
        "CÇĆĈĊČḈ",
        "cçćĉċčḉ",
        "DĎḊḌḎḐḒ",
        "dďḋḍḏḑḓ",
        "EÈÉÊËĒĔĖĘĚȄȆȨḔḖḘḚḜẸẺẼẾỀỂỄỆ",
        "eèéêëēĕėęěȅȇȩḕḗḙḛḝẹẻẽếềểễệ",
        "FḞ",
        "fḟ",
        "GĜĞĠĢǦǴḠ",
        "gĝğġģǧǵḡ",
        "HĤȞḢḤḦḨḪ",
        "hĥȟḣḥḧḩḫẖ",
        "IÌÍÎÏĨĪĬĮİǏȈȊḬḮỈỊ",
        "iìíîïĩīĭįǐȉȋḭḯỉị",
        "JĴ",
        "jĵǰ",
        "KĶǨḰḲḴ",
        "kķǩḱḳḵ",
        "LĹĻĽḶḸḺḼ",
        "lĺļľḷḹḻḽ",
        "MḾṀṂ",
        "mḿṁṃ",
        "NÑŃŅŇǸṄṆṈṊ",
        "nñńņňǹṅṇṉṋ",
        "OÒÓÔÕÖŌŎŐƠǑǪǬȌȎȪȬȮȰṌṎṐṒỌỎỐỒỔỖỘỚỜỞỠỢ",
        "oòóôõöōŏőơǒǫǭȍȏȫȭȯȱṍṏṑṓọỏốồổỗộớờởỡợ",
        "PṔṖ",
        "pṕṗ",
        "RŔŖŘȐȒṘṚṜṞ",
        "rŕŗřȑȓṙṛṝṟ",
        "SŚŜŞŠȘṠṢṤṦṨ",
        "sśŝşšșṡṣṥṧṩ",
        "TŢŤȚṪṬṮṰ",
        "tţťțṫṭṯṱẗ",
        "UÙÚÛÜŨŪŬŮŰŲƯǓǕǗǙǛȔȖṲṴṶṸṺỤỦỨỪỬỮỰ",
        "uùúûüũūŭůűųưǔǖǘǚǜȕȗṳṵṷṹṻụủứừửữự",
        "VṼṾ",
        "vṽṿ",
        "WŴẀẂẄẆẈ",
        "wŵẁẃẅẇẉẘ",
        "XẊẌ",
        "xẋẍ",
        "YÝŶŸȲẎỲỴỶỸ",
        "yýÿŷȳẏẙỳỵỷỹ",
        "ZŹŻŽẐẒẔ",
        "zźżžẑẓẕ",
    ];

    private static readonly FrozenDictionary<char, char> Plain =
        Rows.SelectMany(row => row.Skip(1).Select(accented => (accented, row[0]))).ToFrozenDictionary(p => p.accented, p => p.Item2);

    public static string Fold(string text)
    {
        var plain = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            // Combining marks: text that arrives already decomposed (macOS file names, some editors).
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                plain.Append(Plain.GetValueOrDefault(c, c));
        }
        return plain.ToString();
    }
}
