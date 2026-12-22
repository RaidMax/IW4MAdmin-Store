using System.Net;
using Markdig;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.AspNetCore.Components;

namespace IW4MAdmin.Store.Services;

/// <summary>
/// Turns a description into HTML. Anyone can write one, so HTML in it is shown as text, only web links work, and an image
/// becomes a link: loading it would tell its host who is looking.
/// </summary>
public static class DescriptionMarkdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml().UseAutoLinks().UseSoftlineBreakAsHardlineBreak().Build();

    public static MarkupString Render(string text)
    {
        try
        {
            var document = Markdown.Parse(text, Pipeline);
            foreach (var heading in document.Descendants<HeadingBlock>())
            {
                heading.Level = Math.Min(heading.Level + 2, 6); // the plugin's name is the h2 above it
            }

            foreach (var link in document.Descendants<LinkInline>().ToList())
            {
                link.IsImage = false;
                if (IsWeb(link.GetDynamicUrl?.Invoke() ?? link.Url))
                {
                    link.GetAttributes().AddProperty("rel", "nofollow noopener");
                }
                else
                {
                    link.ReplaceBy(new ContainerInline());
                }
            }

            foreach (var link in document.Descendants<AutolinkInline>().ToList())
            {
                if (!link.IsEmail && IsWeb(link.Url))
                {
                    link.GetAttributes().AddProperty("rel", "nofollow noopener");
                }
                else
                {
                    link.ReplaceBy(new LiteralInline(link.Url));
                }
            }

            return new MarkupString(document.ToHtml(Pipeline));
        }
        catch (ArgumentException)
        {
            // Markdig refuses text that's nested too deeply
            return new MarkupString($"<p>{WebUtility.HtmlEncode(text)}</p>");
        }
    }

    private static bool IsWeb(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is ("https" or "http");
}
