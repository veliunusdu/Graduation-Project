using HomeworkPlatform.Web.Models.Domain;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using System.Text.Json;
namespace HomeworkPlatform.Web.Data;

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : IdentityDbContext<ApplicationUser>(options)
{
    public DbSet<DataInitialization> DataInitializations => Set<DataInitialization>();
    public DbSet<CourseMaterial> CourseMaterials => Set<CourseMaterial>();
    public DbSet<Course> Courses => Set<Course>();
    public DbSet<AssignmentRequirement> AssignmentRequirements => Set<AssignmentRequirement>();
    public DbSet<AssignmentAttachment> AssignmentAttachments => Set<AssignmentAttachment>();
    public DbSet<Assignment> Assignments => Set<Assignment>();
    public DbSet<StudentCourse> StudentCourses => Set<StudentCourse>();
    public DbSet<Submission> Submissions => Set<Submission>();
    public DbSet<SubmissionVersion> SubmissionVersions => Set<SubmissionVersion>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<StudentSummary> StudentSummaries => Set<StudentSummary>();
    public DbSet<AIAnalysis> AIAnalyses => Set<AIAnalysis>();
    public DbSet<AIAnalysisFinding> AIAnalysisFindings => Set<AIAnalysisFinding>();
    public DbSet<AIConversation> AIConversations => Set<AIConversation>();
    public DbSet<AIMessage> AIMessages => Set<AIMessage>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.Entity<DataInitialization>().HasKey(x => x.Key);
        builder.Entity<DataInitialization>().Property(x => x.Key).HasMaxLength(100);
        builder.Entity<CourseMaterial>().HasOne(m=>m.Course).WithMany().HasForeignKey(m=>m.CourseId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<CourseMaterial>().HasIndex(m=>new {m.CourseId,m.Status});
        builder.Entity<CourseMaterial>().ToTable("CourseMaterials",t=>t.HasCheckConstraint("CK_Material_Status","Status BETWEEN 0 AND 3"));
        builder.Entity<Course>().ToTable("Courses", table => table.HasCheckConstraint("CK_Courses_EducationGrade",
            "(EducationLevel = 0 AND GradeLevel BETWEEN 9 AND 12) OR (EducationLevel = 1 AND GradeLevel BETWEEN 1 AND 4)"));
        builder.Entity<Course>().Property(c => c.IsActive).HasDefaultValue(true);
        builder.Entity<Course>().Property(c => c.AllowSharedMaterialSearch).HasDefaultValue(false);
        builder.Entity<Course>().Property(c => c.AllowWebSearch).HasDefaultValue(false);
        builder.Entity<CourseMaterial>().Property(m => m.IsShared).HasDefaultValue(false);
        builder.Entity<Course>().HasOne<ApplicationUser>().WithMany().HasForeignKey(c => c.TeacherId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<Assignment>().HasOne(a => a.Course).WithMany().HasForeignKey(a => a.CourseId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<Assignment>().HasIndex(a => a.AIDraftId).IsUnique();
        builder.Entity<Assignment>().ToTable("Assignments", t => t.HasCheckConstraint("CK_Assignments_Difficulty", "Difficulty BETWEEN 0 AND 2"));
        builder.Entity<AssignmentAttachment>().HasOne(a => a.Assignment).WithMany(a => a.Attachments).HasForeignKey(a => a.AssignmentId).OnDelete(DeleteBehavior.Cascade);
        builder.Entity<AssignmentRequirement>().HasOne(r => r.Assignment).WithMany(a => a.Requirements).HasForeignKey(r => r.AssignmentId).OnDelete(DeleteBehavior.Cascade);
        builder.Entity<AssignmentRequirement>().HasIndex(r => new { r.AssignmentId, r.Order }).IsUnique();
        var rubric = builder.Entity<AssignmentRubricCriterion>();
        rubric.ToTable("AssignmentRubricCriteria", table =>
            table.HasCheckConstraint("CK_Rubric_Points", "Points BETWEEN 1 AND 100"));
        rubric.Property(r => r.Criterion).HasMaxLength(200);
        rubric.Property(r => r.Description).HasMaxLength(1000);
        rubric.HasIndex(r => new { r.AssignmentId, r.Order }).IsUnique();
        builder.Entity<Assignment>().HasMany(a => a.RubricCriteria).WithOne()
            .HasForeignKey(r => r.AssignmentId).OnDelete(DeleteBehavior.Cascade);
        builder.Entity<AssignmentRequirement>().ToTable("AssignmentRequirements", t => {
            t.HasCheckConstraint("CK_Requirements_Weight", "Weight BETWEEN 1 AND 100");
            t.HasCheckConstraint("CK_Requirements_Order", "\"Order\" BETWEEN 1 AND 100");
        });
        builder.Entity<StudentCourse>().HasKey(e => new { e.StudentId, e.CourseId });
        builder.Entity<StudentCourse>().HasOne(e => e.Course).WithMany().HasForeignKey(e => e.CourseId).OnDelete(DeleteBehavior.Cascade);
        builder.Entity<StudentCourse>().HasOne<ApplicationUser>().WithMany().HasForeignKey(e => e.StudentId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<Submission>().HasOne(s => s.Assignment).WithMany().HasForeignKey(s => s.AssignmentId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<Submission>().HasOne<ApplicationUser>().WithMany().HasForeignKey(s => s.StudentId).OnDelete(DeleteBehavior.Restrict);
        builder.Entity<Submission>().HasIndex(s => new { s.AssignmentId, s.StudentId }).IsUnique();
        SaveAsJson(builder.Entity<Submission>().Property(s => s.RubricScores));
        var version = builder.Entity<SubmissionVersion>();
        SaveAsJson(version.Property(v => v.RubricScores));
        version.HasOne(v => v.Assignment).WithMany().HasForeignKey(v => v.AssignmentId).OnDelete(DeleteBehavior.Restrict);
        version.HasOne<ApplicationUser>().WithMany().HasForeignKey(v => v.StudentId).OnDelete(DeleteBehavior.Restrict);
        // Also stops two simultaneous resubmissions from storing the same graded version twice.
        version.HasIndex(v => new { v.AssignmentId, v.StudentId, v.ReviewedAt }).IsUnique();
        version.HasIndex(v => v.StoredFileName);
        var summary = builder.Entity<StudentSummary>();
        summary.HasOne<ApplicationUser>().WithMany().HasForeignKey(s => s.TeacherId).OnDelete(DeleteBehavior.Restrict);
        summary.HasOne<ApplicationUser>().WithMany().HasForeignKey(s => s.StudentId).OnDelete(DeleteBehavior.Restrict);
        summary.HasOne<Course>().WithMany().HasForeignKey(s => s.CourseId).OnDelete(DeleteBehavior.Cascade);
        summary.HasIndex(s => new { s.TeacherId, s.StudentId }).IsUnique().HasFilter("\"CourseId\" IS NULL");
        summary.HasIndex(s => new { s.TeacherId, s.StudentId, s.CourseId }).IsUnique();
        var notification = builder.Entity<Notification>();
        notification.HasOne<ApplicationUser>().WithMany().HasForeignKey(n => n.UserId).OnDelete(DeleteBehavior.Cascade);
        notification.HasOne(n => n.Assignment).WithMany().HasForeignKey(n => n.AssignmentId).OnDelete(DeleteBehavior.Cascade);
        notification.HasIndex(n => new { n.UserId, n.ReadAt });
        // Only reminders have a date, so this allows one reminder per student, assignment and due date.
        notification.HasIndex(n => new { n.UserId, n.AssignmentId, n.DueDate }).IsUnique();
        var analysis = builder.Entity<AIAnalysis>();
        analysis.HasOne(a => a.Submission).WithMany().HasForeignKey(a => a.SubmissionId).OnDelete(DeleteBehavior.Cascade);
        analysis.HasIndex(a => a.SubmissionId).IsUnique()
            .HasFilter($"\"Status\" IN ({(int)AnalysisStatus.Pending}, {(int)AnalysisStatus.Running})");
        analysis.HasIndex(a => new { a.Status, a.StartedAt });
        analysis.HasIndex(a => new { a.SubmissionId, a.SubmissionVersion, a.Id });
        analysis.Property(a => a.ErrorCode).HasMaxLength(50);
        analysis.Property(a => a.OverallSummary).HasMaxLength(6000);
        analysis.Property(a => a.FeedbackDraft).HasMaxLength(AIAnalysis.MaxFeedbackDraftLength);
        analysis.Property(a => a.ModelVersion).HasMaxLength(2048);
        var finding = builder.Entity<AIAnalysisFinding>();
        finding.HasOne(f => f.Analysis).WithMany(a => a.Findings).HasForeignKey(f => f.AIAnalysisId).OnDelete(DeleteBehavior.Cascade);
        finding.HasIndex(f => new { f.AIAnalysisId, f.FindingId }).IsUnique();
        finding.Property(f => f.FindingId).HasMaxLength(100);
        finding.Property(f => f.AgentType).HasMaxLength(30);
        finding.Property(f => f.Category).HasMaxLength(50);
        finding.Property(f => f.Severity).HasMaxLength(10);
        finding.Property(f => f.Status).HasMaxLength(30);
        finding.Property(f => f.Title).HasMaxLength(200);
        finding.Property(f => f.Description).HasMaxLength(6000);
        finding.Property(f => f.Evidence).HasMaxLength(5000);
        finding.Property(f => f.Suggestion).HasMaxLength(4000);
        var conversation = builder.Entity<AIConversation>();
        conversation.HasOne<ApplicationUser>().WithMany().HasForeignKey(c => c.StudentId);
        conversation.HasOne<Course>().WithMany().HasForeignKey(c => c.CourseId);
        conversation.HasOne<Assignment>().WithMany().HasForeignKey(c => c.AssignmentId).OnDelete(DeleteBehavior.Cascade);
        conversation.HasIndex(c => new { c.StudentId, c.CourseId }).IsUnique().HasFilter("\"AssignmentId\" IS NULL");
        conversation.HasIndex(c => new { c.StudentId, c.CourseId, c.AssignmentId }).IsUnique();
        conversation.Property(c => c.TurnCount).IsConcurrencyToken();
        conversation.HasMany(c => c.Messages).WithOne().HasForeignKey(m => m.AIConversationId);
        builder.Entity<AIMessage>().HasIndex(m => new { m.AIConversationId, m.Turn, m.IsAssistant }).IsUnique();
        builder.Entity<AIMessage>().Property(m => m.Content).HasMaxLength(6000);
        builder.Entity<AIMessage>().Property(m => m.NextStep).HasMaxLength(1000);
    }

    private static void SaveAsJson(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<List<RubricScore>> property) =>
        property.HasDefaultValueSql("'[]'").HasConversion(
            scores => JsonSerializer.Serialize(scores, JsonSerializerOptions.Default),
            json => JsonSerializer.Deserialize<List<RubricScore>>(json, JsonSerializerOptions.Default) ?? new(),
            new ValueComparer<List<RubricScore>>((a, b) => a!.SequenceEqual(b!),
                scores => scores.Aggregate(0, (hash, score) => HashCode.Combine(hash, score)), scores => scores.ToList()));
}
