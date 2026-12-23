using System.IO.Compression;
using System.Net;
using System.Text;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Services;
using HomeworkPlatform.Web.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace HomeworkPlatform.Web.Tests;

public class StudentProgressTests
{
    private static async Task GradeAsync(OwnershipFixture f, int submissionId, int grade, params RubricScore[] scores) =>
        await f.ReadAsync(async db =>
        {
            var submission = await db.Submissions.SingleAsync(s => s.Id == submissionId);
            submission.TeacherGrade = grade; submission.ReviewedAt = DateTime.UtcNow; submission.RubricScores = [.. scores];
            return await db.SaveChangesAsync();
        });

    private static async Task AddMaterialAsync(OwnershipFixture f, int courseId, string name, byte[] content)
    {
        var stored = Guid.NewGuid().ToString("N") + ".upload";
        var folder = Path.Combine(f.App.DirectoryPath, "CourseMaterials");
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, stored), content);
        await f.ReadAsync(async db =>
        {
            db.CourseMaterials.Add(new() { CourseId = courseId, OriginalFileName = name, StoredFileName = stored, FileSize = content.Length, Status = MaterialStatus.Failed });
            return await db.SaveChangesAsync();
        });
    }

    private static byte[] Pdf(params string[] pages)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var text in pages) builder.AddPage(595, 842).AddText(text, 12, new PdfPoint(40, 780), font);
        return builder.Build();
    }

    private static byte[] Zip(params (string Name, string Text)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
            foreach (var (name, text) in entries)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write($"<x xmlns:a=\"urn:a\"><a:p><a:r><a:t>{text}</a:t></a:r></a:p></x>");
            }
        return stream.ToArray();
    }

    [Fact]
    public async Task PageShowsOnlyTheStudentsOwnResults()
    {
        using var f = await OwnershipFixture.CreateAsync(); using var student = await f.StudentAsync(); using var teacher = await f.TeacherAsync();
        Assert.Contains("No grades yet", await student.GetStringAsync("/Student/Progress"));
        await GradeAsync(f, f.SubmissionAId, 64, new RubricScore("Table joins", 12, 50), new RubricScore("Naming", 45, 50));
        await GradeAsync(f, f.SubmissionBId, 97, new RubricScore("Classmate criterion", 97, 100));
        await f.ReadAsync(async db =>
        {
            // Past due before the student enrolled, so it is not expected from them.
            db.Assignments.Add(new() { CourseId = f.CourseAId, Title = "Before enrollment", DueDate = DateTime.UtcNow.AddDays(-30) });
            return await db.SaveChangesAsync();
        });

        var html = WebUtility.HtmlDecode(await student.GetStringAsync($"/Student/Progress?courseId={f.CourseAId}"));
        Assert.Matches("(?s)<h2>Strengths</h2>.*Naming<small>.*<b>90%</b>.*<h2>Areas to improve</h2>.*Table joins<small>.*<b>24%</b>", html);
        Assert.Contains("No material in this course mentions this topic", html);
        Assert.Contains("<strong>1 / 2</strong><span>Submitted</span>", html);
        foreach (var hidden in new[] { "Classmate criterion", "97", "Class average", "class average", "Before enrollment" }) Assert.DoesNotContain(hidden, html);

        Assert.Equal(HttpStatusCode.NotFound, (await student.GetAsync($"/Student/Progress?courseId={f.CourseBId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await teacher.GetAsync("/Student/Progress")).StatusCode);
    }

    [Fact]
    public async Task SuggestionsComeFromTheStudentsCourseMaterialsWithoutTheAiService()
    {
        using var f = await OwnershipFixture.CreateAsync(); using var student = await f.StudentAsync();
        await GradeAsync(f, f.SubmissionAId, 30, new RubricScore("Table joins", 10, 50), new RubricScore("Recursion", 20, 50), new RubricScore("Code quality", 0, 50));
        await AddMaterialAsync(f, f.CourseAId, "week-4.pdf", Pdf("Course overview and rules", "A join combines rows of one table with another table"));
        await AddMaterialAsync(f, f.CourseAId, "notes.txt", Encoding.UTF8.GetBytes("Variables and loops only."));
        await AddMaterialAsync(f, f.CourseAId, "broken.pdf", Encoding.UTF8.GetBytes("%PDF-not really about recursion"));
        await AddMaterialAsync(f, f.CourseBId, "other-course.txt", Encoding.UTF8.GetBytes("Recursion and table joins explained."));

        var html = WebUtility.HtmlDecode(await student.GetStringAsync("/Student/Progress"));
        Assert.Matches("(?s)<h3>Table joins <small>.*week-4\\.pdf</a><span>, page 2</span>.*A join combines rows.*Matching words: join, table", html);
        Assert.DoesNotContain("other-course.txt", html);
        Assert.DoesNotContain("notes.txt", html);
        Assert.Equal(2, html.Split("No material in this course mentions this topic").Length - 1);
    }

    [Fact]
    public void TextIsReadFromEveryMaterialType()
    {
        Assert.Equal("page 2", MaterialText.Read(new MemoryStream(Pdf("First", "Second words")), "a.PDF")[1].Place);
        Assert.Equal([("slide 2", "Two"), ("slide 10", "Ten")], MaterialText.Read(new MemoryStream(
            Zip(("ppt/slides/slide10.xml", "Ten"), ("ppt/slides/slide2.xml", "Two"), ("ppt/notesSlides/notesSlide1.xml", "Private note"))), "a.pptx").Select(s => (s.Place!, s.Text)));
        Assert.Contains("Joins", Assert.Single(MaterialText.Read(new MemoryStream(Zip(("word/document.xml", "Joins &amp; keys"))), "a.docx")).Text);
        foreach (var (left, right) in new[] { ("Joins", "join"), ("Testing", "tests"), ("Queries", "query"), ("Döngüler", "döngü"), ("SINIF", "sınıf"), ("Handling", "handle") })
            Assert.Equal(MaterialText.Key(left), MaterialText.Key(right));
        Assert.NotEqual(MaterialText.Key("class"), MaterialText.Key("clarify"));
    }
}
