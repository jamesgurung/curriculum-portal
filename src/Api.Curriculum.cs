using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Net.Http.Headers;

namespace CurriculumPortal;

public static partial class Api
{
  private static void MapCurriculumPaths(IEndpointRouteBuilder app)
  {
    app.MapGet("/courses/public.json", [AllowAnonymous] async (HttpContext context, CourseService courseService, CacheService cache) =>
    {
      var courses = await cache.GetCachedDataAsync<List<CourseEntity>>("courses", () => courseService.ListCoursesAsync());
      var units = await cache.GetCachedDataAsync<List<PublicFacingUnit>>("units", async () => (await courseService.ListUnitsAsync()).Select(unit => new PublicFacingUnit(unit)).ToList());
      var json = $$"""{"courses":{{courses.Data}},"units":{{units.Data}}}""";
      var etag = new EntityTagHeaderValue($"\"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))}\"");

      context.Response.Headers.CacheControl = "public, max-age=86400";
      context.Response.Headers.ETag = etag.ToString();
      if (EntityTagHeaderValue.TryParseList(context.Request.Headers.IfNoneMatch, out var tags)
        && tags.Any(tag => tag.Tag == "*" || tag.Compare(etag, useStrongComparison: false)))
        return Results.StatusCode(304);

      return Results.Content(json, "application/json");
    });

    app.MapGet("/keyknowledge", [AllowAnonymous] async (HttpContext context, string unit, CourseService courseService, CacheService cache) =>
    {
      if (unit?.Length != 36)
      {
        return Results.NotFound();
      }

      var data = await cache.GetCachedDataAsync(unit, () => courseService.GetBlobAsync<KeyKnowledge>(unit));

      context.Response.Headers.CacheControl = "public, max-age=3600";
      if (context.Request.Headers.TryGetValue("If-Modified-Since", out var ims)
          && DateTimeOffset.TryParse(ims, out var clientCacheDate)
          && clientCacheDate >= data.LastUpdated)
      {
        return Results.StatusCode(304);
      }

      context.Response.Headers.LastModified = data.LastUpdated.ToString("R");
      return Results.Content(data.Data, "application/json");
    });

    app.MapGet("/assessments", [Authorize(Roles = Roles.Teacher)] () => Results.Redirect("/")).AllowCookieRedirect();

    app.MapGet("/sitemap.xml", [AllowAnonymous] async (CourseService courseService, AppOptions options) =>
    {
      var courses = await courseService.ListCoursesAsync();
      var courseIds = courses.Select(course => course.RowKey).ToHashSet(StringComparer.Ordinal);
      var units = (await courseService.ListUnitsAsync()).Where(unit => courseIds.Contains(unit.PartitionKey)).ToList();
      var website = options.Website.TrimEnd('/');
      var ns = XNamespace.Get("http://www.sitemaps.org/schemas/sitemap/0.9");

      XElement CreateUrl(string path, DateTimeOffset? lastModified, string priority)
      {
        var metadataUpdatedAt = new DateTimeOffset(2026, 11, 14, 0, 0, 0, TimeSpan.Zero);
        var modifiedAt = lastModified > metadataUpdatedAt ? lastModified.Value : metadataUpdatedAt;
        return new(ns + "url",
          new XElement(ns + "loc", website + path),
          new XElement(ns + "lastmod", modifiedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)),
          new XElement(ns + "priority", priority));
      }

      var urls = new List<XElement>
      {
        CreateUrl("/courses", courses.Select(course => course.Timestamp).Concat(units.Select(unit => unit.Timestamp)).DefaultIfEmpty().Max(), "1")
      };

      foreach (var course in courses)
      {
        var courseUnits = units.Where(unit => unit.PartitionKey == course.RowKey).ToList();
        urls.Add(CreateUrl($"/courses/{Uri.EscapeDataString(course.RowKey)}", courseUnits.Select(unit => unit.Timestamp).Append(course.Timestamp).Max(), "0.6"));
        urls.AddRange(courseUnits.Select(unit => CreateUrl(
          $"/courses/{Uri.EscapeDataString(course.RowKey)}/{Uri.EscapeDataString(unit.RowKey)}", unit.Timestamp, "0.2")));
      }

      return Results.Text(new XDocument(new XDeclaration("1.0", "utf-8", null), new XElement(ns + "urlset", urls)).ToString(), "application/xml; charset=utf-8");
    });

    app.MapGet("/robots.txt", [AllowAnonymous] (AppOptions options) => Results.Text($"""
      User-agent: *
      Allow: /$
      Allow: /courses
      Allow: /sitemap.xml
      Allow: /favicon-96x96.png$
      Allow: /favicon.ico$
      Allow: /apple-touch-icon.png$
      Allow: /css/
      Allow: /js/
      Allow: /lib/
      Allow: /images/
      Allow: /keyknowledge
      Disallow: /

      Sitemap: {options.Website.TrimEnd('/')}/sitemap.xml
      """, "text/plain; charset=utf-8"));

    app.MapDelete("/courses/{courseId}/{unitId}/build", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, IAntiforgery antiforgery, string courseId, string unitId, CourseService courseService, ConfigService config, CacheService cache) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      if (string.IsNullOrWhiteSpace(courseId) || string.IsNullOrWhiteSpace(unitId))
      {
        return Results.BadRequest("Course ID and unit ID are required.");
      }

      var course = await courseService.TryGetCourseAsync(courseId);
      var unit = await courseService.TryGetUnitAsync(courseId, unitId);
      if (course is null || unit is null)
      {
        return Results.NotFound("Assessment not found.");
      }

      if (!context.User.CanEditCourse(course, config))
      {
        return Results.Forbid();
      }

      if (unit.KeyKnowledgeStatus > 0 || unit.AssessmentStatus > 0)
      {
        return Results.BadRequest("You cannot delete a unit which has a key knowledge sheet or assessment.");
      }

      await courseService.DeleteUnitAsync(courseId, unitId);
      cache.Invalidate("units", unitId);
      return Results.NoContent();
    });

    app.MapPost("/courses/{courseId}/{unitId}/build/key-knowledge", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, IAntiforgery antiforgery, string courseId, string unitId, KeyKnowledge keyKnowledge, CourseService courseService, ConfigService config, CacheService cache) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      if (string.IsNullOrWhiteSpace(courseId) || string.IsNullOrWhiteSpace(unitId) || keyKnowledge is null)
      {
        return Results.BadRequest("Data missing.");
      }

      var course = await courseService.TryGetCourseAsync(courseId);
      var unit = await courseService.TryGetUnitAsync(courseId, unitId);
      if (course is null || unit is null)
      {
        return Results.NotFound("Assessment not found.");
      }

      if (!context.User.CanEditCourse(course, config))
      {
        return Results.Forbid();
      }

      var questionBank = await courseService.GetBlobAsync<QuestionBank>(unitId);
      questionBank.Questions ??= [];
      keyKnowledge.RevisionQuiz = [];
      await courseService.UploadBlobAsync(unitId, keyKnowledge);
      var hasKeyKnowledge = keyKnowledge.DeclarativeKnowledge.Count > 0 || keyKnowledge.ProceduralKnowledge.Count > 0;
      unit.KeyKnowledgeStatus = hasKeyKnowledge ? 1 : 0;
      if (!hasKeyKnowledge)
      {
        if (questionBank.Questions.Count > 0)
        {
          questionBank.Questions = [];
          await courseService.UploadBlobAsync(unitId, questionBank);
        }

        unit.RevisionQuizStatus = 0;
      }
      else
      {
        unit.RevisionQuizStatus = questionBank.Questions.Count == 0 ? 0 : 1;
      }
      unit.EvaluationUpdatedAt = DateTimeOffset.UtcNow;
      await courseService.UpdateUnitAsync(unit);
      cache.Invalidate("units");

      cache.Update(unitId, JsonSerializer.Serialize(keyKnowledge, JsonDefaults.CamelCase));
      return Results.NoContent();
    });

    app.MapPost("/courses/{courseId}/{unitId}/build/quiz", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, IAntiforgery antiforgery, string courseId, string unitId, QuestionBank questionBank, CourseService courseService, ConfigService config, CacheService cache) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      if (string.IsNullOrWhiteSpace(courseId) || string.IsNullOrWhiteSpace(unitId) || questionBank is null)
      {
        return Results.BadRequest("Data missing.");
      }

      var course = await courseService.TryGetCourseAsync(courseId);
      var unit = await courseService.TryGetUnitAsync(courseId, unitId);
      if (course is null || unit is null)
      {
        return Results.NotFound("Assessment not found.");
      }

      if (!context.User.CanEditCourse(course, config))
      {
        return Results.Forbid();
      }

      questionBank.Questions ??= [];
      await courseService.UploadBlobAsync(unitId, questionBank);

      unit.RevisionQuizStatus = questionBank.Questions.Count == 0 ? 0 : 1;
      await courseService.UpdateUnitAsync(unit);
      cache.Invalidate("units");

      return Results.NoContent();
    });

    app.MapPost("/courses/{courseId}/{unitId}/build/assessment", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, IAntiforgery antiforgery, string courseId, string unitId, Assessment assessment, CourseService courseService, ConfigService config, CacheService cache) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      if (string.IsNullOrWhiteSpace(courseId) || string.IsNullOrWhiteSpace(unitId) || assessment is null)
      {
        return Results.BadRequest("Data missing.");
      }

      var course = await courseService.TryGetCourseAsync(courseId);
      var unit = await courseService.TryGetUnitAsync(courseId, unitId);
      if (course is null || unit is null)
      {
        return Results.NotFound("Assessment not found.");
      }

      if (!context.User.CanEditCourse(course, config))
      {
        return Results.Forbid();
      }

      await courseService.UploadBlobAsync(unitId, assessment);
      unit.AssessmentStatus = assessment.Sections.SelectMany(o => o.Questions).Any() ? 1 : 0;
      unit.EvaluationUpdatedAt = DateTimeOffset.UtcNow;
      await courseService.UpdateUnitAsync(unit);
      cache.Invalidate("units");

      return Results.NoContent();
    });

    app.MapPost("/courses/{courseId}/{unitId}/build/{item}-complete", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, IAntiforgery antiforgery, string courseId, string unitId, string item, CourseService courseService, ConfigService config, CacheService cache) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      if (string.IsNullOrWhiteSpace(courseId) || string.IsNullOrWhiteSpace(unitId) || string.IsNullOrWhiteSpace(item))
      {
        return Results.BadRequest("Data missing.");
      }

      var course = await courseService.TryGetCourseAsync(courseId);
      var unit = await courseService.TryGetUnitAsync(courseId, unitId);
      if (course is null || unit is null)
      {
        return Results.NotFound("Assessment not found.");
      }

      if (!context.User.CanEditCourse(course, config))
      {
        return Results.Forbid();
      }

      switch (item.ToLowerInvariant())
      {
        case "key-knowledge":
          var storedKeyKnowledge = await courseService.GetBlobAsync<KeyKnowledge>(unitId);
          var keyKnowledgeError = GetKeyKnowledgeCompletionError(storedKeyKnowledge);
          if (keyKnowledgeError is not null)
          {
            return Results.BadRequest(keyKnowledgeError);
          }
          if (unit.KeyKnowledgeStatus != 2)
            unit.EvaluationUpdatedAt = DateTimeOffset.UtcNow;
          unit.KeyKnowledgeStatus = 2;
          break;
        case "quiz":
          var questionBank = await courseService.GetBlobAsync<QuestionBank>(unitId);
          questionBank.Questions ??= [];
          if (questionBank.Questions.Count == 0)
          {
            return Results.BadRequest("At least one quiz question is required.");
          }
          if (questionBank.Questions.Any(o => string.IsNullOrWhiteSpace(o.Question)))
          {
            return Results.BadRequest("Quiz questions cannot be blank.");
          }
          if (questionBank.Questions.Any(o => string.IsNullOrWhiteSpace(o.CorrectAnswer)))
          {
            return Results.BadRequest("Every quiz question must have a correct answer.");
          }
          if (questionBank.Questions.Any(o => string.IsNullOrWhiteSpace(o.IncorrectAnswer1) || string.IsNullOrWhiteSpace(o.IncorrectAnswer2) || string.IsNullOrWhiteSpace(o.IncorrectAnswer3)))
          {
            return Results.BadRequest("Every quiz question must have three incorrect answers.");
          }
          var keyKnowledge = await courseService.GetBlobAsync<KeyKnowledge>(unitId);
          keyKnowledge.RevisionQuiz = BuildRevisionQuiz(questionBank);
          await courseService.UploadBlobAsync(unitId, keyKnowledge);
          cache.Update(unitId, JsonSerializer.Serialize(keyKnowledge, JsonDefaults.CamelCase));
          unit.RevisionQuizStatus = 2;
          break;
        case "assessment":
          var assessment = await courseService.GetBlobAsync<Assessment>(unitId);
          var assessmentError = GetAssessmentCompletionError(assessment);
          if (assessmentError is not null)
          {
            return Results.BadRequest(assessmentError);
          }
          if (unit.AssessmentStatus != 2)
            unit.EvaluationUpdatedAt = DateTimeOffset.UtcNow;
          unit.AssessmentStatus = 2;
          break;
        default:
          return Results.BadRequest("Invalid item specified.");
      }

      await courseService.UpdateUnitAsync(unit);
      cache.Invalidate("units");
      return Results.NoContent();
    });

    app.MapPut("/courses/{courseId}/build/sort-units", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, IAntiforgery antiforgery, string courseId, UnitSortOrder model, CourseService courseService, ConfigService config, CacheService cache) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      if (string.IsNullOrWhiteSpace(courseId) || model.Order is null || model.Order.Count == 0)
      {
        return Results.BadRequest("Data missing.");
      }

      var course = await courseService.TryGetCourseAsync(courseId);
      if (course is null)
      {
        return Results.NotFound("Course not found.");
      }

      if (!context.User.CanEditCourse(course, config))
      {
        return Results.Forbid();
      }

      var units = (await courseService.ListUnitsAsync(courseId, context.RequestAborted)).ToDictionary(unit => unit.RowKey, StringComparer.Ordinal);
      var orderedUnits = new List<UnitEntity>(model.Order.Count);
      var seen = new HashSet<string>(StringComparer.Ordinal);
      foreach (var unitId in model.Order)
      {
        if (unitId is null || !units.TryGetValue(unitId, out var unit))
          return Results.NotFound($"Unit {unitId} not found.");
        if (!seen.Add(unitId))
          return Results.BadRequest("Each unit can only appear once.");
        orderedUnits.Add(unit);
      }

      try
      {
        if (!await courseService.TryUpdateUnitOrderAsync(orderedUnits, context.RequestAborted))
          return Results.Conflict("A unit changed while sorting. Refresh the course and try again.");
      }
      finally
      {
        // A previous batch may have committed before a later batch failed.
        cache.Invalidate("units");
      }
      return Results.NoContent();
    });

    app.MapPut("/courses/{courseId}/build/{property}", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, IAntiforgery antiforgery, string courseId, string property, SingleValueModel model, CourseService courseService, ConfigService config, CacheService cache, BromcomAssessmentService bromcomCache) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      if (string.IsNullOrWhiteSpace(courseId) || model is null || string.IsNullOrWhiteSpace(property))
      {
        return Results.BadRequest("Data missing.");
      }

      var course = await courseService.TryGetCourseAsync(courseId);
      if (course is null)
      {
        return Results.NotFound("Course not found.");
      }

      if (!context.User.CanEditCourse(course, config))
      {
        return Results.Forbid();
      }

      var value = model.Value?.Trim() ?? string.Empty;
      var evaluationChanged = false;
      switch (property.ToLowerInvariant())
      {
        case "intent":
          evaluationChanged = course.Intent != value;
          course.Intent = value;
          break;
        case "specification":
          evaluationChanged = course.Specification != value;
          course.Specification = value;
          break;
        case "bromcom-subject":
          if (!context.User.IsInRole(Roles.Admin))
          {
            return Results.Forbid();
          }
          var bromcomSubject = bromcomCache.Subjects.FirstOrDefault(subject => string.Equals(subject, value, StringComparison.OrdinalIgnoreCase));
          if (value.Length > 0 && bromcomSubject is null)
          {
            return Results.BadRequest("Invalid Bromcom subject specified.");
          }
          course.BromcomSubject = bromcomSubject ?? string.Empty;
          break;
        case "icon":
          if (!context.User.IsInRole(Roles.Admin))
          {
            return Results.Forbid();
          }
          course.Icon = value;
          break;
        case "assignment-length":
          if (!context.User.IsInRole(Roles.Admin))
          {
            return Results.Forbid();
          }
          if (!int.TryParse(value, out var assignmentLength) || assignmentLength < 0 || assignmentLength > 99)
          {
            return Results.BadRequest("Assignment length must be a whole number from 0 to 99.");
          }
          course.AssignmentLength = assignmentLength;
          break;
        default:
          return Results.BadRequest("Invalid property specified.");
      }

      if (evaluationChanged)
        course.EvaluationUpdatedAt = DateTimeOffset.UtcNow;
      await courseService.UpdateCourseAsync(course);
      cache.Invalidate("courses");
      if (string.Equals(property, "bromcom-subject", StringComparison.OrdinalIgnoreCase))
      {
        var assessmentProgress = (await courseService.ListUnitsAsync(courseId))
          .Select(unit => new { UnitId = unit.RowKey, Progress = bromcomCache.GetCompletionProgress(course, unit) })
          .Where(item => item.Progress is not null)
          .ToDictionary(item => item.UnitId, item => item.Progress, StringComparer.Ordinal);
        return Results.Ok(assessmentProgress);
      }

      return Results.NoContent();
    });

    app.MapPut("/courses/{courseId}/{unitId}/build/{property}", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, IAntiforgery antiforgery, string courseId, string unitId, string property, SingleValueModel model, CourseService courseService, ConfigService config, CacheService cache, BromcomAssessmentService bromcomCache) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      if (string.IsNullOrWhiteSpace(courseId) || string.IsNullOrWhiteSpace(unitId) || string.IsNullOrWhiteSpace(property) || model is null)
      {
        return Results.BadRequest("Data missing.");
      }

      var course = await courseService.TryGetCourseAsync(courseId);
      if (course is null)
      {
        return Results.NotFound("Course not found.");
      }

      if (!context.User.CanEditCourse(course, config))
      {
        return Results.Forbid();
      }

      var unit = await courseService.TryGetUnitAsync(courseId, unitId);
      if (unit is null)
      {
        return Results.NotFound("Unit not found.");
      }

      var value = model.Value?.Trim() ?? string.Empty;
      var evaluationChanged = false;
      switch (property.ToLowerInvariant())
      {
        case "rename":
          evaluationChanged = unit.Title != value;
          unit.Title = value;
          break;
        case "why-this":
          evaluationChanged = unit.WhyThis != value;
          unit.WhyThis = value;
          break;
        case "why-now":
          evaluationChanged = unit.WhyNow != value;
          unit.WhyNow = value;
          break;
        case "scheme-url":
          unit.SchemeUrl = value;
          break;
        case "assessment-url":
          unit.AssessmentUrl = value;
          break;
        case "mark-scheme-url":
          unit.MarkSchemeUrl = value;
          break;
        case "checklist":
          if (!context.User.IsInRole(Roles.Admin))
          {
            var submittedStatuses = value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
              .Select(pair => pair.Split(',', StringSplitOptions.TrimEntries)).ToList();
            if (submittedStatuses.Any(parts => parts.Length != 2 || string.IsNullOrEmpty(parts[0]) || parts[1] is not "0" and not "1" and not "2")
              || submittedStatuses.GroupBy(parts => parts[0], StringComparer.Ordinal).Any(group => group.Count() > 1))
              return Results.BadRequest("Invalid checklist.");

            var exemptIds = (unit.Checklist ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
              .Select(pair => pair.Split(',', StringSplitOptions.TrimEntries))
              .Where(parts => parts.Length > 1 && parts[1] == "2" && config.ChecklistItems.Any(item => item.Id == parts[0]))
              .Select(parts => parts[0]).ToHashSet(StringComparer.Ordinal);
            if (submittedStatuses.Any(parts => parts[1] == "2" && !exemptIds.Contains(parts[0]))
              || exemptIds.Any(id => !submittedStatuses.Any(parts => parts[0] == id && parts[1] == "2")))
              return Results.Forbid();
          }

          unit.Checklist = value;
          break;
        case "bromcom-column":
          if (value.Length == 0)
          {
            unit.BromcomColumn = string.Empty;
            break;
          }

          var bromcomColumnParts = value.Split('|');
          if (bromcomColumnParts.Length != 4
            || string.IsNullOrWhiteSpace(course.BromcomSubject)
            || bromcomCache.AssessmentColumns?.Any(column => column.Id.HasValue
              && column.YearGroup == unit.YearGroup
              && string.Equals(column.Subject?.Trim(), course.BromcomSubject?.Trim(), StringComparison.OrdinalIgnoreCase)
              && string.Equals(column.Subject?.Trim(), bromcomColumnParts[0], StringComparison.Ordinal)
              && string.Equals(column.YearGroup.Value.ToString(CultureInfo.InvariantCulture), bromcomColumnParts[1], StringComparison.Ordinal)
              && string.Equals(column.Term?.Trim() ?? string.Empty, bromcomColumnParts[2], StringComparison.Ordinal)
              && string.Equals(column.Id.Value.ToString(CultureInfo.InvariantCulture), bromcomColumnParts[3], StringComparison.Ordinal)) != true)
          {
            return Results.BadRequest("Invalid Bromcom assessment column specified.");
          }

          unit.BromcomColumn = value;
          break;
        case "term":
          if (value is not "Autumn" and not "Spring" and not "Summer")
          {
            return Results.BadRequest("Invalid term specified.");
          }

          evaluationChanged = unit.Term != value;
          unit.Term = value;
          break;
        default:
          return Results.BadRequest("Invalid property specified.");
      }

      if (evaluationChanged)
        unit.EvaluationUpdatedAt = DateTimeOffset.UtcNow;
      await courseService.UpdateUnitAsync(unit);
      cache.Invalidate("units");
      if (string.Equals(property, "bromcom-column", StringComparison.OrdinalIgnoreCase))
      {
        return Results.Ok(bromcomCache.GetCompletionProgress(course, unit));
      }

      return Results.NoContent();
    });

    app.MapPost("/courses/{courseId}/build", [Authorize(Roles = Roles.Teacher)] async (HttpContext context, IAntiforgery antiforgery, string courseId, NewUnitModel model, CourseService courseService, ConfigService config, CacheService cache) =>
    {
      var csrfError = await ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null)
      {
        return csrfError;
      }

      if (string.IsNullOrWhiteSpace(courseId) || string.IsNullOrWhiteSpace(model.Title) || model.YearGroup < 7 || model.YearGroup > 13)
      {
        return Results.BadRequest("Invalid data.");
      }

      var course = await courseService.TryGetCourseAsync(courseId);
      if (course is null)
      {
        return Results.NotFound("Course not found.");
      }

      if (!context.User.CanEditCourse(course, config))
      {
        return Results.Forbid();
      }

      var unit = new UnitEntity
      {
        PartitionKey = courseId,
        RowKey = Guid.NewGuid().ToString("D"),
        Title = model.Title.Trim(),
        YearGroup = model.YearGroup,
        AssessmentUrl = string.Empty,
        Checklist = string.Empty,
        KeyKnowledgeStatus = 0,
        AssessmentStatus = 0,
        MarkSchemeUrl = string.Empty,
        EvaluationUpdatedAt = DateTimeOffset.UtcNow
      };

      await courseService.UpdateUnitAsync(unit);
      cache.Invalidate("units");
      return Results.Json(unit);
    });
  }
}
