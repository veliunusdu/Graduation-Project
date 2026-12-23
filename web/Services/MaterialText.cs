using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using UglyToad.PdfPig;
namespace HomeworkPlatform.Web.Services;

/// <summary>Reads course files as plain text and reduces words to comparable keys, without the AI service.</summary>
public static partial class MaterialText
{
    private const int MaxPages = 300, MaxCharacters = 1_000_000, SectionLength = 900;

    /// <param name="Place">Page or slide, when the file has them.</param>
    public sealed record Section(string? Place, string Text)
    {
        public HashSet<string> Keys { get; } = Words(Text).Select(Key).ToHashSet();
    }

    public static List<Section> Read(Stream file, string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".pdf" => Pdf(file),
        ".pptx" => Slides(file),
        ".docx" => Document(file),
        _ => Split(new StreamReader(file, Encoding.UTF8).ReadToEnd().Split('\n'))
    };

    private static List<Section> Pdf(Stream file)
    {
        using var document = PdfDocument.Open(file);
        return Limit(document.GetPages().Take(MaxPages)
            .Select(page => new Section($"page {page.Number}", string.Join(' ', page.GetWords().Select(word => word.Text)))));
    }

    private static List<Section> Slides(Stream file)
    {
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        return Limit(archive.Entries.Select(entry => (Entry: entry, Match: SlideName().Match(entry.FullName))).Where(item => item.Match.Success)
            .Select(item => (item.Entry, Number: int.Parse(item.Match.Groups[1].Value, CultureInfo.InvariantCulture)))
            .OrderBy(item => item.Number).Take(MaxPages)
            .Select(item => new Section($"slide {item.Number}", string.Join(' ', Paragraphs(item.Entry)))));
    }

    private static List<Section> Document(Stream file)
    {
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        return archive.GetEntry("word/document.xml") is { } entry ? Split(Paragraphs(entry)) : [];
    }

    // Word and PowerPoint both keep text in "t" elements inside "p" paragraphs.
    private static IEnumerable<string> Paragraphs(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new() { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 50_000_000 });
        var paragraph = new StringBuilder();
        var inText = false;
        while (reader.Read())
        {
            if (reader.LocalName == "t") inText = reader.NodeType == XmlNodeType.Element && !reader.IsEmptyElement;
            else if (inText && reader.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace) paragraph.Append(reader.Value);
            else if (reader.LocalName is "tab" or "br") paragraph.Append(' ');
            else if (reader.LocalName == "p" && reader.NodeType == XmlNodeType.EndElement)
            {
                yield return paragraph.ToString();
                paragraph.Clear();
            }
        }
    }

    private static List<Section> Split(IEnumerable<string> lines)
    {
        return Limit(Sections());
        IEnumerable<Section> Sections()
        {
            var text = new StringBuilder();
            foreach (var line in lines)
            {
                if (text.Length > 0 && text.Length + line.Length > SectionLength)
                {
                    yield return new(null, text.ToString());
                    text.Clear();
                }
                text.Append(line.Trim()).Append(' ');
            }
            yield return new(null, text.ToString());
        }
    }

    private static List<Section> Limit(IEnumerable<Section> sections)
    {
        var length = 0;
        return sections.TakeWhile(section => (length += section.Text.Length) <= MaxCharacters)
            .Where(section => !string.IsNullOrWhiteSpace(section.Text)).ToList();
    }

    public static IEnumerable<string> Words(string text) => Word().Matches(text).Select(match => match.Value);

    /// <summary>Folds case and accents and drops common English and Turkish endings, so "Joins" matches "join" and "Döngüler" matches "döngü".</summary>
    public static string Key(string word)
    {
        var folded = new StringBuilder(word.Length);
        foreach (var letter in word.Replace('ı', 'i').Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(letter) != UnicodeCategory.NonSpacingMark) folded.Append(char.ToLowerInvariant(letter));
        var key = TurkishPlural().Replace(folded.ToString(), "");
        if (key.EndsWith("ies") && key.Length > 5) key = key[..^3] + "y";
        else if (!key.EndsWith("ss"))
            foreach (var ending in new[] { "ing", "ed", "es", "s", "e" })
                if (key.EndsWith(ending) && key.Length - ending.Length >= (ending.Length > 1 ? 4 : 3)) { key = key[..^ending.Length]; break; }
        return key.Length > 6 ? key[..6] : key;
    }

    [GeneratedRegex(@"[\p{L}\p{N}]{3,}")] private static partial Regex Word();
    [GeneratedRegex(@"(?<=\w{3})(ler|lar)\w{0,4}$")] private static partial Regex TurkishPlural();
    [GeneratedRegex(@"^ppt/slides/slide(\d{1,6})\.xml$")] private static partial Regex SlideName();
}
