using System.Net;
using System.Text;
using HomeworkPlatform.Web.Models.Domain;
using HomeworkPlatform.Web.Services.AI;
using HomeworkPlatform.Web.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomeworkPlatform.Web.Tests;

public class LiveAssignmentReviewTests
{
    [LiveAssignmentReviewFact]
    public async Task TeacherSeesMissingAuthorInputThenReadyAndNoSource()
    {
        var endpoint = new Uri(Environment.GetEnvironmentVariable("EDUPILOT_ASSIGNMENT_REVIEW_LIVE_AI_URL")!);
        Assert.True(endpoint.IsLoopback && endpoint.Scheme is "http" or "https" && endpoint.AbsolutePath == "/",
            "Use the base URL of an isolated local Python service with an empty vector index.");
        using var fixture = await OwnershipFixture.CreateAsync(app => app.ConfigureServices = services =>
            services.Configure<AIServiceOptions>(o => { o.BaseUrl = endpoint.ToString(); o.TimeoutSeconds = 120; }));
        using var teacher = await fixture.TeacherAsync();

        const string description = """
            Design a database for a university library.
            1. Create Books, Members and Loans tables.
            2. Define primary and foreign keys.
            3. Add at least five books, three members and five loan records.
            4. Write SQL queries that:
               - List all books and their authors.
               - Show each loan with the member's name and book title.
               - Find books that have not been returned.
               - Count the number of loans for each member.
            5. Briefly explain the relationships between your tables.
            """;
        await fixture.ReadAsync(async db =>
        {
            var assignment = await db.Assignments.SingleAsync(a => a.Id == fixture.AssignmentAId);
            assignment.Title = "Library Management Database";
            assignment.Description = description;
            await db.SaveChangesAsync();
            return true;
        });
        async Task<string> Check()
        {
            using var response = await FormClient.PostAsync(teacher, $"/Assignments/Check/{fixture.AssignmentAId}",
                new(), $"/Assignments/Details/{fixture.AssignmentAId}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadAsStringAsync();
        }

        Assert.Contains("<strong>no_source</strong>", await Check());

        using var service = new HttpClient { BaseAddress = endpoint };
        using var material = new MultipartFormDataContent
        {
            { new StringContent("""
                LIBRARY MANAGEMENT DATABASE DESIGN
                Books and loans use primary and foreign keys. A query listing books with their authors needs stored author data.
                If each book has one author, store the author's name in Books.Author.
                For several authors, Authors and BookAuthors are one example of a relational design.
                """, Encoding.UTF8, "text/plain"), "file", "library-notes.txt" },
            { new StringContent("51"), "material_id" },
            { new StringContent(fixture.CourseAId.ToString(System.Globalization.CultureInfo.InvariantCulture)), "course_id" },
            { new StringContent("HighSchool"), "education_level" },
            { new StringContent("9"), "grade_level" }
        };
        using var processed = await service.PostAsync("documents/process", material);
        Assert.True(processed.IsSuccessStatusCode, await processed.Content.ReadAsStringAsync());
        var revise = await Check();
        Assert.Contains("<strong>revise</strong>", revise);
        Assert.Contains("<q>List all books and their authors.</q>", revise);

        await fixture.ReadAsync(async db =>
        {
            var assignment = await db.Assignments.SingleAsync(a => a.Id == fixture.AssignmentAId);
            assignment.Requirements.Add(new AssignmentRequirement
            {
                Title = "Author data", Description = "Store exactly one author name per book in Books.Author.", Weight = 100, Order = 1
            });
            await db.SaveChangesAsync();
            return true;
        });
        var ready = await Check();
        Assert.Contains("<strong>ready</strong>", ready);
        Assert.DoesNotContain("<q>List all books and their authors.</q>", ready);
    }

    private sealed class LiveAssignmentReviewFactAttribute : FactAttribute
    {
        public LiveAssignmentReviewFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EDUPILOT_ASSIGNMENT_REVIEW_LIVE_AI_URL")))
                Skip = "Set EDUPILOT_ASSIGNMENT_REVIEW_LIVE_AI_URL to an isolated local Python service.";
        }
    }
}
