using IW4MAdmin.Store.Services;

namespace IW4MAdmin.Store.Tests;

public class DescriptionTests
{
    private static string Render(string text) => DescriptionMarkdown.Render(text).Value.Trim();

    [Theory]
    [InlineData("## Setup", "<h4>Setup</h4>")]
    [InlineData("**bold** and `!vote <map>`", "<p><strong>bold</strong> and <code>!vote &lt;map&gt;</code></p>")]
    [InlineData("- one\n- two", "<ul>\n<li>one</li>\n<li>two</li>\n</ul>")]
    [InlineData("one\ntwo", "<p>one<br />\ntwo</p>")] // as in descriptions written before Markdown worked
    [InlineData("[docs](https://example.com)", "<p><a href=\"https://example.com\" rel=\"nofollow noopener\">docs</a></p>")]
    [InlineData("<https://example.com>", "<p><a href=\"https://example.com\" rel=\"nofollow noopener\">https://example.com</a></p>")]
    public void Markdown_is_rendered(string text, string expected) => Assert.Equal(expected, Render(text));

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("a <img src=x onerror=alert(1)> b")]
    [InlineData("[x](javascript:alert(1))")]
    [InlineData("[x](JaVaScRiPt&colon;alert(1))")]
    [InlineData("[x][y]\n\n[y]: javascript:alert(1)")]
    [InlineData("<javascript:alert(1)>")]
    [InlineData("[x](data:text/html;base64,PHN2Zz4=)")]
    [InlineData("[x](/auth/signout)")]
    [InlineData("[x](//example.com)")]
    [InlineData("![x](javascript:alert(1))")]
    public void Unsafe_text_makes_no_elements_or_links(string text)
    {
        var html = Render(text);
        Assert.DoesNotContain("<a", html);
        Assert.DoesNotContain("<img", html);
        Assert.DoesNotContain("<script", html);
    }

    [Fact]
    public void Attributes_cannot_be_broken_out_of() =>
        Assert.DoesNotContain("\" onclick", Render("[x](<https://example.com/\" onclick=\"alert(1)> \"t\\\" onclick=\\\"y\")"));

    [Fact]
    public void Images_become_links() =>
        Assert.Equal("<p><a href=\"https://example.com/a.png\" rel=\"nofollow noopener\">shot</a></p>", Render("![shot](https://example.com/a.png)"));

    [Fact]
    public void Text_nested_too_deeply_is_shown_as_it_is() => Assert.StartsWith("<p>&gt;&gt;", Render(new string('>', 8000) + "<b>"));
}
