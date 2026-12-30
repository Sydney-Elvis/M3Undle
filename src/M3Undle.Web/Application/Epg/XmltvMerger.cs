using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace M3Undle.Web.Application.Epg;

/// <summary>Combines the compiled guides of several providers into one.</summary>
public static class XmltvMerger
{
    /// <summary>
    /// Merges guides given in provider order. A guide ID in more than one comes from the first that has
    /// programmes for it, and is written once.
    /// </summary>
    public static string Merge(IReadOnlyList<string> guides) => Combine(guides, keepIds: null);

    /// <summary>Keeps only the named channels and their programmes.</summary>
    public static string Filter(string guide, IReadOnlySet<string> keepIds) => Combine([guide], keepIds);

    private static string Combine(IReadOnlyList<string> guides, IReadOnlySet<string>? keepIds)
    {
        var owners = new Dictionary<string, (int Guide, bool HasProgrammes)>(StringComparer.Ordinal);
        for (var i = 0; i < guides.Count; i++)
        {
            foreach (var element in Elements(guides[i]))
            {
                var isProgramme = element.Name.LocalName == "programme";
                if (element.Attribute(isProgramme ? "channel" : "id")?.Value is not { } id
                    || (keepIds is not null && !keepIds.Contains(id)))
                    continue;

                if (!owners.TryGetValue(id, out var owner) || (isProgramme && !owner.HasProgrammes))
                    owners[id] = (i, isProgramme);
            }
        }

        var output = new StringBuilder();
        using (var text = new StringWriter(output))
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings { Indent = false }))
        {
            // Guides are stored and served as UTF-8. WriteStartDocument would declare the StringWriter's UTF-16.
            writer.WriteProcessingInstruction("xml", "version=\"1.0\" encoding=\"utf-8\"");
            writer.WriteStartElement("tv");
            writer.WriteAttributeString("generator-info-name", "M3Undle");

            // XMLTV lists every channel before the first programme.
            var written = new HashSet<string>(StringComparer.Ordinal);
            foreach (var kind in (string[])["channel", "programme"])
            {
                for (var i = 0; i < guides.Count; i++)
                {
                    foreach (var element in Elements(guides[i]).Where(x => x.Name.LocalName == kind))
                    {
                        var isChannel = kind == "channel";
                        if (element.Attribute(isChannel ? "id" : "channel")?.Value is { } id
                            && owners.TryGetValue(id, out var owner)
                            && owner.Guide == i
                            && (!isChannel || written.Add(id)))
                        {
                            element.WriteTo(writer);
                        }
                    }
                }
            }

            writer.WriteEndElement();
        }

        return output.ToString();
    }

    // Read one channel or programme at a time; a guide can be far larger than its DOM should be.
    private static IEnumerable<XElement> Elements(string guide)
    {
        if (string.IsNullOrWhiteSpace(guide))
            yield break;

        using var reader = XmlReader.Create(new StringReader(guide), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        reader.MoveToContent();
        reader.Read();
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName is "channel" or "programme")
                yield return (XElement)XNode.ReadFrom(reader);
            else
                reader.Read();
        }
    }
}
