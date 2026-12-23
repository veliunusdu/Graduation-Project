using ClosedXML.Excel;
using HomeworkPlatform.Web.Models;
namespace HomeworkPlatform.Web.Services;

/// <summary>The analytics page as an Excel file: one sheet for the student table, one for every grade.</summary>
public static class AnalyticsWorkbook
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    public static byte[] Create(AnalyticsGradeSheet data, bool showCourse)
    {
        using var workbook = new XLWorkbook();
        var students = AddSheet(workbook, "Students", ["Student", "Email", "Average grade", "Submitted", "Assigned", "Overdue and missing",
            "Late", "Latest grade", "Change from earlier average", "Needs attention", "Reason"]);
        var grades = AddSheet(workbook, "Grades", ["Student", "Email", .. data.Assignments.Select(item => showCourse ? $"{item.Title} ({item.CourseName})" : item.Title)]);
        for (var i = 0; i < data.Rows.Count; i++)
        {
            var row = i + 2;
            var student = data.Rows[i].Student;
            // Values are written as typed cells, so a name that starts with "=" stays text.
            XLCellValue[] values = [student.Name, student.Email, Number(student.Average), student.Submitted, student.Assigned, student.OverdueMissing,
                student.Late, Number(student.LatestGrade), Number(student.Trend), student.NeedsAttention ? "Yes" : "No", string.Join("; ", student.AttentionReasons)];
            for (var column = 0; column < values.Length; column++) students.Cell(row, column + 1).Value = values[column];
            grades.Cell(row, 1).Value = student.Name;
            grades.Cell(row, 2).Value = student.Email;
            for (var column = 0; column < data.Rows[i].Cells.Count; column++)
                grades.Cell(row, column + 3).Value = data.Rows[i].Cells[column] switch
                {
                    null => Blank.Value,
                    { Grade: { } grade } => grade,
                    { State: StudentAssignmentState.Overdue } => "Overdue",
                    { State: StudentAssignmentState.NotSubmitted } => "Not submitted",
                    _ => "Awaiting review"
                };
        }
        students.Columns(3, 10).Width = 14;
        students.Column(11).Width = 60;
        if (data.Assignments.Count > 0) grades.Columns(3, data.Assignments.Count + 2).Width = 18;
        using var output = new MemoryStream();
        workbook.SaveAs(output);
        return output.ToArray();
    }

    private static IXLWorksheet AddSheet(XLWorkbook workbook, string name, IReadOnlyList<string> headers)
    {
        var sheet = workbook.AddWorksheet(name);
        for (var i = 0; i < headers.Count; i++) sheet.Cell(1, i + 1).Value = headers[i];
        sheet.Row(1).Style.Font.Bold = true;
        sheet.Row(1).Style.Alignment.WrapText = true;
        sheet.SheetView.Freeze(1, 1);
        sheet.Column(1).Width = 26;
        sheet.Column(2).Width = 30;
        return sheet;
    }

    private static XLCellValue Number(double? value) => value.HasValue ? Math.Round(value.Value, 1, MidpointRounding.AwayFromZero) : Blank.Value;
}
