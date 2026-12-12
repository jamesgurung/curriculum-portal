using Microsoft.Graph.Beta;
using Microsoft.Kiota.Abstractions.Authentication;

namespace CurriculumPortal.Tests.Infrastructure;

internal static class TeamsGraph
{
  public static TeamsService Create(CourseService courses, HttpClient http) =>
    new(TestOptions.Create(), courses, new GraphServiceClient(http, new AnonymousAuthenticationProvider(), "https://graph.example.test/beta"));
}
