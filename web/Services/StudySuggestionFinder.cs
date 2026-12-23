using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Models;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Services.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
namespace HomeworkPlatform.Web.Services;

/// <summary>Finds course materials that mention a student's weak topics by comparing words, so it also works without the AI service.</summary>
public class StudySuggestionFinder(ApplicationDbContext database, MaterialFileStore files, IMemoryCache cache, ILogger<StudySuggestionFinder> logger)
{
    private const int MaxTopics = 4, MaterialsPerTopic = 2, MaterialsPerCourse = 40, ExcerptLength = 220;

    // Words that say how work is graded rather than what it is about.
    private static readonly HashSet<string> Ignored = """
        the and for with from that this your you are use using used uses each all any its has have not into can must should will when what how why
        code quality work works answer answers student students assignment homework project exercise task point points criterion criteria rubric grade
        correct correctly correctness clear clearly clarity complete completeness completed good right proper properly explain explains explanation
        write written writing show shows include includes example examples requirement requirements general overall presentation introduction basic basics
        ve ile bir icin için olan olarak gibi her daha dogru doğru kod kalite kalitesi odev ödev odevi ödevi soru cevap puan olcut ölçüt aciklama açıklama
        ornek örnek yazma kullanma kullanimi kullanımı genel temel giris giriş calisma çalışma proje konu
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(MaterialText.Key).ToHashSet();

    private sealed record Source(CourseMaterial Material, HashSet<string> NameKeys, List<MaterialText.Section> Sections);

    public async Task<List<StudySuggestion>> FindAsync(IEnumerable<ProgressTopic> weakTopics, CancellationToken ct)
    {
        var topics = weakTopics.Take(MaxTopics).ToList();
        var courseIds = topics.Select(topic => topic.Course.Id).Distinct().ToList();
        var sources = new Dictionary<int, List<Source>>();
        foreach (var courseId in courseIds)
        {
            var materials = await database.CourseMaterials.AsNoTracking().Where(m => m.CourseId == courseId)
                .OrderByDescending(m => m.Id).Take(MaterialsPerCourse).ToListAsync(ct);
            sources[courseId] = materials.Select(m => new Source(m, Keys(Path.GetFileNameWithoutExtension(m.OriginalFileName)), Read(m))).ToList();
        }
        return topics.Select(topic => new StudySuggestion(topic, Match(topic, sources[topic.Course.Id]))).ToList();
    }

    private static HashSet<string> Keys(string text) => MaterialText.Words(text).Select(MaterialText.Key).Where(key => !Ignored.Contains(key)).ToHashSet();

    private static List<StudyMaterial> Match(ProgressTopic topic, List<Source> sources)
    {
        var name = Keys(topic.Name);
        var all = Keys(topic.Context).Union(name).ToHashSet();
        var total = sources.Sum(source => source.Sections.Count);
        // Rare words say more about a topic than words found on every page.
        var weights = all.ToDictionary(key => key, key => (name.Contains(key) ? 2 : 1)
            * Math.Log(1 + (double)total / Math.Max(1, sources.Sum(source => source.Sections.Count(section => section.Keys.Contains(key))))));
        return sources.SelectMany(source => source.Sections.Select(section =>
            {
                var found = all.Where(key => section.Keys.Contains(key) || source.NameKeys.Contains(key)).ToHashSet();
                return (source.Material, Section: section, Found: found, Score: found.Sum(key => weights[key]));
            }))
            // At least half of the topic's own words, or several words from its description.
            .Where(item => item.Found.Count >= 3 || (name.Count > 0 && 2 * item.Found.Count(name.Contains) >= name.Count))
            .GroupBy(item => item.Material.Id).Select(group => group.MaxBy(item => item.Score))
            .OrderByDescending(item => item.Score).ThenBy(item => item.Material.OriginalFileName).Take(MaterialsPerTopic)
            .Select(item => new StudyMaterial(item.Material.Id, item.Material.OriginalFileName, item.Section.Place,
                Excerpt(item.Section.Text, item.Found),
                MaterialText.Words(item.Section.Text + " " + Path.GetFileNameWithoutExtension(item.Material.OriginalFileName))
                    .Where(word => item.Found.Contains(MaterialText.Key(word))).DistinctBy(MaterialText.Key).Take(5).Select(word => word.ToLowerInvariant()).ToList()))
            .ToList();
    }

    private static string Excerpt(string text, HashSet<string> found)
    {
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var first = MaterialText.Words(text).FirstOrDefault(word => found.Contains(MaterialText.Key(word)));
        var start = Math.Max(0, (first == null ? 0 : text.IndexOf(first, StringComparison.Ordinal)) - 60);
        // Cut at spaces, which also keeps surrogate pairs whole.
        if (start > 0) start = text.IndexOf(' ', start) + 1;
        var end = Math.Min(text.Length, start + ExcerptLength);
        if (end < text.Length && text.LastIndexOf(' ', end) is var space && space > start) end = space;
        return (start > 0 ? "… " : "") + text[start..end] + (end < text.Length ? " …" : "");
    }

    // Stored files never change, so their text is kept in memory after the first read.
    private List<MaterialText.Section> Read(CourseMaterial material) => cache.GetOrCreate(("material-text", material.StoredFileName), entry =>
    {
        entry.SlidingExpiration = TimeSpan.FromHours(1);
        try
        {
            using var file = files.OpenRead(material.StoredFileName);
            return file == null ? [] : MaterialText.Read(file, material.OriginalFileName);
        }
        catch (Exception exception)
        {
            // A damaged or protected file must not break the student's page.
            logger.LogWarning("Material {MaterialId} could not be read as text ({ExceptionType}).", material.Id, exception.GetType().Name);
            return [];
        }
    })!;
}
