using System.Text;
using OcFleet.Core;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests for the SVG allow list, including a contract test
/// showing that the pinned terminal renderer output satisfies it. Keep the
/// pinned fixture in step with the renderer contract test in
/// plugin/test/e2e/visual-harness.test.tsx.
/// </summary>
public sealed class SvgAttachmentContentTests
{
    private const string Open = """<svg xmlns="http://www.w3.org/2000/svg">""";

    // Exact output of renderTerminalFrameSvg('a & b <c> "d"   \n\nsecond line\n\n\n', { cols: 20, rows: 4 })
    // pinned by plugin/test/e2e/visual-harness.test.tsx. The renderer ends the
    // document with a trailing newline; a multi-line raw string literal omits
    // the newline before its closing delimiter, so it is appended explicitly.
    private const string PinnedTerminalRendererOutput =
        """
        <svg xmlns="http://www.w3.org/2000/svg" width="192" height="96" viewBox="0 0 192 96">
        <rect width="192" height="96" fill="#0b0f14"/>
        <g fill="#d7dde5" font-family="Menlo, 'DejaVu Sans Mono', monospace" font-size="14">
        <text x="12.0 20.4 28.8 37.2 45.6 54.0 62.4 70.8 79.2 87.6 96.0 104.4 112.8" y="26" xml:space="preserve">a &amp; b &lt;c&gt; &quot;d&quot;</text>
        <text x="12.0" y="44" xml:space="preserve"></text>
        <text x="12.0 20.4 28.8 37.2 45.6 54.0 62.4 70.8 79.2 87.6 96.0" y="62" xml:space="preserve">second line</text>
        </g>
        </svg>
        """
        + "\n";

    [Fact]
    public void ValidateAcceptsPinnedTerminalRendererOutput()
    {
        var content = Encoding.UTF8.GetBytes(PinnedTerminalRendererOutput);

        Exception error = Record.Exception(() => SvgAttachmentContent.Validate(content));

        Assert.Null(error);
    }

    [Fact]
    public void ValidateAcceptsEveryAllowedElementAndAttribute()
    {
        var content = Encoding.UTF8.GetBytes(
            """<?xml version="1.0" encoding="utf-8"?><!-- frame -->"""
            + """<svg xmlns="http://www.w3.org/2000/svg" width="1" height="1" viewBox="0 0 1 1">"""
            + """<title>t</title><desc>d \ url(x)</desc><rect fill="#000"/>"""
            + """<g font-family="monospace" font-size="14" font-weight="bold">"""
            + """<text x="1" y="1" xml:space="preserve"><tspan><![CDATA[<a>]]></tspan></text></g><svg/></svg>""");

        Exception error = Record.Exception(() => SvgAttachmentContent.Validate(content));

        Assert.Null(error);
    }

    [Theory]
    [InlineData(Open + "<script>alert(1)</script></svg>")]
    [InlineData(Open + "<foreignObject/></svg>")]
    [InlineData(Open + "<image/></svg>")]
    [InlineData(Open + "<style>a{}</style></svg>")]
    [InlineData(Open + """<rect onload="alert(1)"/></svg>""")]
    [InlineData(Open + """<rect href="https://example.com/a"/></svg>""")]
    [InlineData(Open + """<rect style="fill:red"/></svg>""")]
    [InlineData(Open + """<rect fill="url(#a)"/></svg>""")]
    [InlineData(Open + """<rect fill="URL(https://example.com/a)"/></svg>""")]
    [InlineData(Open + """<rect fill="u\72l(#a)"/></svg>""")]
    [InlineData("""<!DOCTYPE svg [<!ENTITY a "b">]><svg xmlns="http://www.w3.org/2000/svg">&a;</svg>""")]
    [InlineData(Open + "&undeclared;</svg>")]
    [InlineData("""<?xml-stylesheet href="a.css"?><svg xmlns="http://www.w3.org/2000/svg"/>""")]
    [InlineData("""<g xmlns="http://www.w3.org/2000/svg"/>""")]
    [InlineData("<svg/>")]
    [InlineData("""<svg xmlns="http://www.w3.org/1999/xhtml"/>""")]
    [InlineData(Open + """<rect xmlns="urn:other"/></svg>""")]
    [InlineData("""<svg xmlns="http://www.w3.org/2000/svg" xmlns:l="http://www.w3.org/1999/xlink" l:href="a"/>""")]
    [InlineData(Open + """<rect xml:base="https://example.com/"/></svg>""")]
    [InlineData(Open + "<rect></svg>")]
    [InlineData(Open + "\u001b[0m</svg>")]
    [InlineData("""<?xml version="1.0" encoding="no-such-encoding"?><svg xmlns="http://www.w3.org/2000/svg"/>""")]
    [InlineData("not xml")]
    [InlineData("")]
    public void ValidateRejectsContentOutsideTheAllowList(string svg)
    {
        var content = Encoding.UTF8.GetBytes(svg);

        FleetException error = Assert.Throws<FleetException>(() => SvgAttachmentContent.Validate(content));

        Assert.Equal("invalid_attachment_content", error.Code);
    }

    [Fact]
    public void ValidateDoesNotQuoteRejectedContent()
    {
        var content = Encoding.UTF8.GetBytes(Open + "<secretmarker></svg>");

        FleetException error = Assert.Throws<FleetException>(() => SvgAttachmentContent.Validate(content));

        Assert.DoesNotContain("secretmarker", error.Message, StringComparison.Ordinal);
    }

}
