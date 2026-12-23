using Microsoft.Data.Sqlite;
using HomeworkPlatform.Web.Services.Files;
using Microsoft.Extensions.Options;
namespace HomeworkPlatform.Web.Data;

/// <summary>
/// Puts the team's shared starting data in place on a computer that has no database yet.
/// An existing database is never touched.
/// </summary>
public static class SharedDatabase
{
    public static void CopyIfMissing(IServiceProvider services)
    {
        var configuration = services.GetRequiredService<IConfiguration>();
        var environment = services.GetRequiredService<IHostEnvironment>();
        if (!environment.IsDevelopment() || configuration["SharedData:Folder"] is not { Length: > 0 } folder) return;
        var source = Path.GetFullPath(folder, environment.ContentRootPath);
        var database = Path.Combine(source, "homework.db");
        var target = new SqliteConnectionStringBuilder(DatabaseConfiguration.GetConnectionString(configuration, environment)).DataSource;
        if (target is "" or ":memory:" || File.Exists(target) || !File.Exists(database)) return;

        // Uploaded files go first and the database last, so an interrupted copy is simply repeated on the next start.
        CopyFiles("CourseMaterials", services.GetRequiredService<IOptions<MaterialFileOptions>>().Value.RootPath);
        CopyFiles("SubmissionFiles", services.GetRequiredService<IOptions<SubmissionFileOptions>>().Value.RootPath);
        CopyFiles("AssignmentFiles", services.GetRequiredService<IOptions<AssignmentFileOptions>>().Value.RootPath);
        // Files left beside a deleted database would be applied to the new one.
        File.Delete(target + "-wal");
        File.Delete(target + "-shm");
        var partial = target + ".partial";
        File.Copy(database, partial, overwrite: true);
        File.SetAttributes(partial, FileAttributes.Normal);
        File.Move(partial, target);
        services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SharedDatabase)).LogInformation("Started with the shared data in {Folder}.", source);

        void CopyFiles(string name, string root)
        {
            var from = Path.Combine(source, name);
            if (!Directory.Exists(from)) return;
            var to = Directory.CreateDirectory(Path.GetFullPath(root, environment.ContentRootPath)).FullName;
            foreach (var file in Directory.GetFiles(from, "*.upload"))
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        }
    }
}
