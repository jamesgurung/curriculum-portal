using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace CurriculumPortal;

[Authorize(Roles = Roles.Admin)]
public class ExemptionsModel(ConfigService config) : PageModel
{
  public List<(int Id, string Label)> Available { get; } = [];
  public List<(int Id, string Label)> Exempt { get; } = [];
  public string Error { get; private set; }

  public async Task OnGetAsync()
  {
    var ids = await config.GetExemptionsAsync(HttpContext.RequestAborted);
    var students = config.Students.Select(student => (
      student.Id,
      Label: string.IsNullOrEmpty(student.TutorGroup) ? student.DisplayName : $"{student.DisplayName} ({student.TutorGroup})"
    )).ToList();
    var labelCounts = students.CountBy(student => student.Label, StringComparer.OrdinalIgnoreCase)
      .ToDictionary(StringComparer.OrdinalIgnoreCase);

    foreach (var student in students)
    {
      var list = ids.Contains(student.Id) ? Exempt : Available;
      list.Add((student.Id, labelCounts[student.Label] > 1 ? $"{student.Label} · {student.Id}" : student.Label));
    }

    foreach (var id in ids.Except(students.Select(student => student.Id)).Order())
      Exempt.Add((id, $"Student ID {id}"));
  }

  public Task<IActionResult> OnPostAddAsync(int? studentId) => SetExemptionAsync(studentId, true);

  public Task<IActionResult> OnPostRemoveAsync(int? studentId) => SetExemptionAsync(studentId, false);

  private async Task<IActionResult> SetExemptionAsync(int? studentId, bool exempt)
  {
    if (studentId is not int id || (exempt && !config.Students.Any(student => student.Id == id)))
      Error = "Select a valid student.";
    else if (await config.TrySetExemptionAsync(id, exempt, HttpContext.RequestAborted))
      return RedirectToPage();
    else
      Error = "The exemptions changed while saving. Please try again.";

    await OnGetAsync();
    return Page();
  }
}
