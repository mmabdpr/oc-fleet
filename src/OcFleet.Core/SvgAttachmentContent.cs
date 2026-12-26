using System.Xml;

namespace OcFleet.Core;

/// <summary>
/// Accepts only the inert SVG subset used by terminal screenshots: shapes and
/// text with plain presentation attributes. SVG can carry scripts and external
/// references, so anything outside the allow list is rejected. Errors never
/// quote the rejected content.
/// </summary>
public static class SvgAttachmentContent
{
    public const string MediaType = "image/svg+xml";

    private const string SvgNamespace = "http://www.w3.org/2000/svg";

    private static readonly HashSet<string> Elements =
    [
        with(StringComparer.Ordinal),
        "svg", "g", "rect", "text", "tspan", "title", "desc",
    ];

    private static readonly HashSet<string> Attributes =
    [
        with(StringComparer.Ordinal),
        "width", "height", "viewBox", "x", "y", "fill", "font-family", "font-size", "font-weight",
    ];

    public static void Validate(byte[] content)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        };

        try
        {
            using var reader = XmlReader.Create(new MemoryStream(content, writable: false), settings);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.ProcessingInstruction)
                {
                    throw Rejected("processing instructions are not allowed");
                }

                if (reader.NodeType == XmlNodeType.Element)
                {
                    ValidateElement(reader);
                }
            }
        }
        catch (XmlException)
        {
            throw Rejected("it is not well-formed XML without a document type");
        }
    }

    private static void ValidateElement(XmlReader reader)
    {
        if (reader.NamespaceURI != SvgNamespace
            || !Elements.Contains(reader.LocalName)
            || (reader.Depth == 0 && reader.LocalName != "svg"))
        {
            throw Rejected("it contains an element that is not allowed");
        }

        while (reader.MoveToNextAttribute())
        {
            ValidateAttribute(reader);
        }
    }

    private static void ValidateAttribute(XmlReader reader)
    {
        var allowed = reader.Name switch
        {
            "xmlns" => reader.Value == SvgNamespace,
            "xml:space" => true,
            _ => Attributes.Contains(reader.Name),
        };

        if (!allowed
            || reader.Value.Contains("url(", StringComparison.OrdinalIgnoreCase)
            || reader.Value.Contains('\\', StringComparison.Ordinal))
        {
            throw Rejected("it contains an attribute that is not allowed");
        }
    }

    private static FleetException Rejected(string reason) =>
        new($"SVG attachment rejected: {reason}", "invalid_attachment_content");
}
