using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CurriculumPortal;

public static partial class Api
{
  private static void MapSyncPaths(WebApplication app)
  {
    app.MapPut("/api/users", [AllowAnonymous] async (HttpContext context, [FromHeader(Name = "X-Api-Key")] string auth, ConfigService config, AppOptions options) =>
    {
      if (string.IsNullOrEmpty(options.SyncApiKey)) return Results.Conflict("An sync API key is not configured.");
      if (auth != options.SyncApiKey) return Results.Unauthorized();

      if (!context.Request.HasFormContentType) return Results.BadRequest();
      IFormFileCollection formFiles;
      try
      {
        formFiles = (await context.Request.ReadFormAsync(context.RequestAborted)).Files;
      }
      catch (BadHttpRequestException ex)
      {
        return Results.StatusCode(ex.StatusCode);
      }
      catch (InvalidDataException)
      {
        return Results.BadRequest();
      }
      // ASP.NET Core's multipart reader uses plain IOException for these two framing errors.
      catch (IOException ex) when (ex.Message.StartsWith("Unexpected end of Stream,", StringComparison.Ordinal) ||
        ex.Message == "Unexpected data found on the boundary line.")
      {
        return Results.BadRequest();
      }

      if (formFiles.Count != 2) return Results.BadRequest();
      if (formFiles.Any(o => o.Length == 0)) return Results.BadRequest();
      var teachersFile = formFiles.FirstOrDefault(o => o.Name == "teachers");
      var studentsFile = formFiles.FirstOrDefault(o => o.Name == "students");
      if (teachersFile is null || studentsFile is null) return Results.BadRequest();

      var teachersCsv = await ReadCsvAsync(teachersFile, context.RequestAborted);
      var studentsCsv = await ReadCsvAsync(studentsFile, context.RequestAborted);

      var error = await config.TryImportRostersAsync(teachersCsv, studentsCsv);
      return error is null ? Results.NoContent() : Results.BadRequest(error);

      static async Task<string> ReadCsvAsync(IFormFile file, CancellationToken cancellationToken)
      {
        using var reader = new StreamReader(file.OpenReadStream());
        return await reader.ReadToEndAsync(cancellationToken);
      }
    });

    app.MapGet("/api/completion/{dueDate}", [AllowAnonymous] async (DateOnly dueDate, [FromHeader(Name = "X-Api-Key")] string auth, AssignmentService assignmentService, AppOptions options) =>
    {
      if (string.IsNullOrEmpty(options.SyncApiKey)) return Results.Conflict("An sync API key is not configured.");
      if (auth != options.SyncApiKey) return Results.Unauthorized();
      if (dueDate >= DateOnly.FromDateTime(DateTime.UtcNow)) return Results.BadRequest("Due date must be in the past.");

      var students = await assignmentService.GetStudentsWithCompletionAsync(dueDate);
      return Results.Json(new
      {
        dueDate,
        completedQuestions = students.Sum(o => o.CompletedQuestions),
        totalQuestions = students.Sum(o => o.TotalQuestions)
      });
    });
  }
}
