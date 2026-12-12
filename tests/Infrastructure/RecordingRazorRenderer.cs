using Microsoft.AspNetCore.Mvc;

namespace CurriculumPortal.Tests.Infrastructure;

internal sealed class RecordingRazorRenderer : IRazorViewRenderer
{
  public string ViewPath { get; private set; }
  public CompletionEmailViewModel Model { get; private set; }

  public Task<string> RenderAsync<TModel>(ActionContext context, string viewPath, TModel model)
  {
    ViewPath = viewPath;
    Model = (CompletionEmailViewModel)(object)model;
    return Task.FromResult("rendered completion email");
  }
}
