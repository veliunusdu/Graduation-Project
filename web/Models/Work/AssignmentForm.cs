using System.ComponentModel.DataAnnotations;
using HomeworkPlatform.Web.Models.Domain;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
namespace HomeworkPlatform.Web.Models.Work;
public class AssignmentForm
{
    [Required, StringLength(200)] public string Title { get; set; } = "";
    [StringLength(10000), Display(Name = "Requirements")] public string? Description { get; set; }
    [Required, DataType(DataType.Date)] public DateTime? DueDate { get; set; }
    public AssignmentDraftForm? Draft { get; set; }
    /// <summary>Posted by the rubric editor, so a request without it leaves the saved rubric alone.</summary>
    public bool RubricEdited { get; set; }
    [MaxLength(8, ErrorMessage = "A rubric can have up to 8 criteria.")] public List<RubricRowForm> Rubric { get; set; } = [];
    public List<IFormFile> Attachments { get; set; } = [];
    [BindNever, ValidateNever] public IReadOnlyList<AssignmentAttachment> ExistingAttachments { get; set; } = [];
}

public class RubricRowForm
{
    [Required, StringLength(200)] public string Criterion { get; set; } = "";
    [StringLength(1000)] public string? Description { get; set; }
    [Required, Range(1, 100)] public int? Points { get; set; }
}

public class AssignmentDraftForm
{
    public string? Token { get; set; }
    [EnumDataType(typeof(Difficulty))] public Difficulty? Difficulty { get; set; }
    [StringLength(4000)] public string? LearningObjectives { get; set; }
    [MaxLength(8)] public List<AssignmentRequirementForm> Requirements { get; set; } = [];
    [MaxLength(8)] public List<AssignmentRubricForm> Rubric { get; set; } = [];
}

public class AssignmentRequirementForm
{
    [Required, StringLength(200)] public string Title { get; set; } = "";
    [Required, StringLength(1000)] public string Description { get; set; } = "";
    [Range(1, 100)] public int Weight { get; set; }
}

public class AssignmentRubricForm
{
    [Required, StringLength(200)] public string Criterion { get; set; } = "";
    [Required, StringLength(1000)] public string Description { get; set; } = "";
    [Range(1, 100)] public int Points { get; set; }
}
