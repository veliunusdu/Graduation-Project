using System.Net;
using HomeworkPlatform.Web.Data;
using HomeworkPlatform.Web.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HomeworkPlatform.Web.Tests;

public class SharedDatabaseTests
{
    private static string Shared => Path.Combine(ProvisioningProcess.Root, "shared-db", "web");

    [Fact]
    public async Task FreshCopyStartsWithTheSharedDataAndEveryStoredFile()
    {
        using var app = new AuthWebApplicationFactory { EnableInitialData = true, SharedDataFolder = Shared };
        Directory.CreateDirectory(app.DirectoryPath);
        await File.WriteAllTextAsync(app.DatabasePath + "-wal", "left over from a deleted database");
        using var teacher = app.NewClient(); using var student = app.NewClient();
        Assert.Equal("/Teacher", (await FormClient.LoginAsync(teacher, "teacher@edupilot.local", "Teacher-Start8!")).Headers.Location!.OriginalString);
        Assert.Equal("/Student", (await FormClient.LoginAsync(student, "student1@edupilot.local", "Student-Start8!")).Headers.Location!.OriginalString);

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Equal((4, 3), (await db.Users.CountAsync(), await db.Courses.CountAsync()));
        // Everything the database refers to must be in the folder too, or downloads fail for whoever gets the project.
        var materials = await db.CourseMaterials.Select(m => m.Id).ToListAsync();
        Assert.NotEmpty(materials);
        foreach (var id in materials) Assert.Equal(HttpStatusCode.OK, (await teacher.GetAsync($"/CourseMaterials/Download/{id}")).StatusCode);
        var stored = (await db.Submissions.Select(s => s.StoredFileName).Concat(db.SubmissionVersions.Select(v => v.StoredFileName)).ToListAsync()).OfType<string>()
            .Select(name => Path.Combine(app.DirectoryPath, "SubmissionFiles", name))
            .Concat((await db.AssignmentAttachments.Select(a => a.StoredFileName).ToListAsync()).Select(name => Path.Combine(app.DirectoryPath, "AssignmentFiles", name)));
        Assert.All(stored, path => Assert.True(File.Exists(path), path));
    }

    [Fact]
    public async Task ExistingDatabaseIsNeverReplaced()
    {
        using var app = new AuthWebApplicationFactory { SharedDataFolder = Shared };
        Directory.CreateDirectory(app.DirectoryPath);
        await File.WriteAllBytesAsync(app.DatabasePath, []);
        using var client = app.NewClient();
        await client.GetAsync("/Account/Login");
        using var scope = app.Services.CreateScope();
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Users.CountAsync());
        Assert.False(Directory.Exists(Path.Combine(app.DirectoryPath, "CourseMaterials")));
    }
}
