using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;

namespace CurriculumPortal;

public static partial class Api
{
  private static void MapCourseAiPaths(IEndpointRouteBuilder app)
  {
    app.MapPost("/courses/build/ai/import", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, IAntiforgery antiforgery, SingleValueModel model, CourseService courseService, ConfigService config, AIService ai) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      if (string.IsNullOrWhiteSpace(model?.Value))
      {
        return Results.BadRequest("Text assessment data is required.");
      }

      var courses = await courseService.ListCoursesAsync(context.RequestAborted);
      if (!courses.Any(course => context.User.CanEditCourse(course, config)))
      {
        return Results.Forbid();
      }

      return StreamAiOperation(ct => ai.ImportTextAssessmentAsync(model.Value, ct), context.RequestAborted);
    });

    app.MapGet("/courses/build/ai/createquizzes", [Authorize(Roles = Roles.Admin)] async (AIService ai, CancellationToken cancellationToken) =>
    {
      try
      {
        var processed = await ai.CreateQuizQuestionsAsync(cancellationToken);
        return Results.Text($"{processed} quizzes created", "text/plain");
      }
      catch (InsufficientTokensException ex)
      {
        return CreateInsufficientTokensResult(ex);
      }
    });

    app.MapPost("/courses/{courseId}/build/ai/generatemarkscheme", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, IAntiforgery antiforgery, string courseId, AssessmentQuestion question, CourseService courseService, ConfigService config, AIService ai, CancellationToken cancellationToken) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      if (string.IsNullOrWhiteSpace(question?.Question))
      {
        return Results.BadRequest("Question is required.");
      }

      if (!string.IsNullOrEmpty(question.MarkScheme))
      {
        return Results.BadRequest("Mark scheme already exists");
      }

      var courses = await courseService.ListCoursesAsync(cancellationToken);
      if (!courses.Any(course => context.User.CanEditCourse(course, config)))
      {
        return Results.Forbid();
      }

      try
      {
        var markScheme = await ai.GenerateMarkSchemeAsync(courseId, question, cancellationToken);
        return Results.Content(JsonSerializer.Serialize(markScheme, JsonDefaults.CamelCase), "application/json");
      }
      catch (InsufficientTokensException ex)
      {
        return CreateInsufficientTokensResult(ex);
      }
    });

    app.MapPost("/courses/build/ai/generatekeyknowledge", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, IAntiforgery antiforgery, SingleValueModel model, CourseService courseService, ConfigService config, AIService ai) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      if (string.IsNullOrWhiteSpace(model?.Value))
      {
        return Results.BadRequest("Learning outcomes are required.");
      }

      var courses = await courseService.ListCoursesAsync(context.RequestAborted);
      if (!courses.Any(course => context.User.CanEditCourse(course, config)))
      {
        return Results.Forbid();
      }

      return StreamAiOperation(ct => ai.GenerateKeyKnowledgeAsync(model.Value, ct), context.RequestAborted);
    });

    app.MapPost("/courses/{courseId}/{unitId}/build/ai/enhancekeyknowledge", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, IAntiforgery antiforgery, string courseId, string unitId, EnhanceKeyKnowledgeRequest model, CourseService courseService, ConfigService config, AIService ai) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      var hasStatements = model is not null
        && ((model.DeclarativeKnowledge?.Any(o => !string.IsNullOrWhiteSpace(o)) ?? false)
          || (model.ProceduralKnowledge?.Any(o => !string.IsNullOrWhiteSpace(o)) ?? false));
      if (string.IsNullOrWhiteSpace(courseId) || string.IsNullOrWhiteSpace(unitId) || !hasStatements)
      {
        return Results.BadRequest("Add key knowledge statements before enhancing them.");
      }

      var course = await courseService.TryGetCourseAsync(courseId, context.RequestAborted);
      var unit = await courseService.TryGetUnitAsync(courseId, unitId, context.RequestAborted);
      if (course is null || unit is null)
      {
        return Results.NotFound("Assessment not found.");
      }

      if (!context.User.CanEditCourse(course, config))
      {
        return Results.Forbid();
      }

      var units = await courseService.ListUnitsAsync(courseId, context.RequestAborted);
      return StreamAiOperation(ct => ai.EnhanceKeyKnowledgeAsync(course, unit, units, model, ct), context.RequestAborted);
    });

    app.MapPost("/courses/{courseId}/build/ai/enhancerationales", [Authorize(Roles = Roles.Admin)] async (HttpContext context, IAntiforgery antiforgery, string courseId, CourseService courseService, CacheService cache, AIService ai) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      if (string.IsNullOrWhiteSpace(courseId))
      {
        return Results.BadRequest("Course ID is required.");
      }

      var course = await courseService.TryGetCourseAsync(courseId, context.RequestAborted);
      if (course is null)
      {
        return Results.NotFound("Course not found.");
      }

      var units = await courseService.ListUnitsAsync(courseId, context.RequestAborted);
      if (units.Count == 0)
      {
        return Results.BadRequest("This course has no units to enhance.");
      }

      if (units.Count > 100)
      {
        return Results.BadRequest("This course has too many units to update safely in one transaction.");
      }

      var unitGroups = new[] { units };
      if (courseId == "gcse-mathematics")
      {
        string[] prefixes = ["Foundation - ", "Foundation Plus - ", "Higher - "];
        unitGroups = prefixes.Select(prefix => units.Where(unit => unit.Title?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true).ToList()).ToArray();
        if (unitGroups.Sum(group => group.Count) != units.Count)
          return Results.BadRequest("Every unit title must start with 'Foundation - ', 'Foundation Plus - ', or 'Higher - '. No changes were made.");

        if (unitGroups.Any(group => group.Count == 0))
          return Results.BadRequest("Foundation, Foundation Plus, and Higher must each contain at least one unit. No changes were made.");
      }

      var expectedUnitIds = units.Select(unit => unit.RowKey).ToHashSet(StringComparer.Ordinal);
      return StreamAiOperation(async ct =>
      {
        var responses = await Task.WhenAll(unitGroups.Select(group => ai.EnhanceCourseRationalesAsync(course, group, ct)));
        var rationales = responses.SelectMany(response => response).ToList();
        if (rationales.Count != units.Count)
          throw new InvalidOperationException("The AI did not return every unit exactly once. No changes were made.");

        var rationalesById = new Dictionary<string, UnitRationaleResponse>(StringComparer.Ordinal);
        foreach (var rationale in rationales)
        {
          if (string.IsNullOrWhiteSpace(rationale.UnitId) || string.IsNullOrWhiteSpace(rationale.WhyThis) || string.IsNullOrWhiteSpace(rationale.WhyNow)
            || !rationalesById.TryAdd(rationale.UnitId, rationale))
            throw new InvalidOperationException("The AI returned duplicate or incomplete unit rationales. No changes were made.");
        }

        if (!expectedUnitIds.SetEquals(rationalesById.Keys))
          throw new InvalidOperationException("The AI returned incorrect unit IDs. No changes were made.");

        var currentUnits = await courseService.ListUnitsAsync(courseId, ct);
        if (currentUnits.Count != units.Count || !expectedUnitIds.SetEquals(currentUnits.Select(unit => unit.RowKey)))
          throw new InvalidOperationException("The course units changed while the rationales were being enhanced. No changes were made.");

        await courseService.UpdateUnitRationalesAsync(units, rationalesById, ct);
        cache.Invalidate("units");
        return new { updated = units.Count };
      }, context.RequestAborted);
    });

    app.MapPost("/courses/build/ai/generatequestions", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, IAntiforgery antiforgery, GenerateQuestionsRequest model, CourseService courseService, ConfigService config, AIService ai) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      if (model is null || model.MultipleChoiceCount is < 0 or > 20 || model.ShortAnswerCount is < 0 or > 20 || model.DeclarativeKnowledge is null || model.DeclarativeKnowledge.Count == 0)
      {
        return Results.BadRequest("Invalid request data.");
      }

      var courses = await courseService.ListCoursesAsync(context.RequestAborted);
      if (!courses.Any(course => context.User.CanEditCourse(course, config)))
      {
        return Results.Forbid();
      }

      return StreamAiOperation(ct => ai.GenerateQuestionsAsync(model, ct), context.RequestAborted);
    });

    app.MapPost("/courses/{courseId}/{unitId}/build/ai/generatequiz", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, IAntiforgery antiforgery, string courseId, string unitId, CourseService courseService, ConfigService config, AIService ai) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      if (string.IsNullOrWhiteSpace(courseId) || string.IsNullOrWhiteSpace(unitId))
      {
        return Results.BadRequest("Data missing.");
      }

      var course = await courseService.TryGetCourseAsync(courseId, context.RequestAborted);
      var unit = await courseService.TryGetUnitAsync(courseId, unitId, context.RequestAborted);
      if (course is null || unit is null)
      {
        return Results.NotFound("Assessment not found.");
      }

      if (!context.User.CanEditCourse(course, config))
      {
        return Results.Forbid();
      }

      var keyKnowledge = await courseService.GetBlobAsync<KeyKnowledge>(unitId, context.RequestAborted);
      if (keyKnowledge.DeclarativeKnowledge.Count == 0)
      {
        return Results.BadRequest("Key knowledge is required before generating quiz questions.");
      }

      return StreamAiOperation(async ct =>
      {
        var questions = await ai.GenerateQuizQuestionsAsync(unit, keyKnowledge, ct);
        return new QuestionBank { Questions = questions };
      }, context.RequestAborted);
    });

    app.MapGet("/courses/{courseId}/build/summary", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, string courseId, CourseService courseService, ConfigService config, AIService ai, CancellationToken cancellationToken) =>
    {
      var course = await courseService.TryGetCourseAsync(courseId, cancellationToken);
      if (course is null)
      {
        return Results.NotFound("Course not found.");
      }

      if (!context.User.CanEditCourse(course, config))
      {
        return Results.Forbid();
      }

      var units = await courseService.ListUnitsAsync(courseId, cancellationToken);
      if (units.Count == 0)
      {
        return Results.Text("No units found for this course.", "text/plain", Encoding.UTF8);
      }

      var summary = await ai.SummariseCourseAsync(course, units, cancellationToken);
      return Results.Text(summary, "text/plain", Encoding.UTF8);
    });
  }
}
