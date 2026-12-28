using System.Xml.Linq;
using TfmAudit.NuGet;

namespace NuGetTrace;

internal static class PackagePin
{
    private const string Marker = "pinned versions to fix vulnerabilities";

    internal static string? Edit(string text, string package, NuGetVersion goal)
    {
        var document = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
        var project = document.Root!;
        if (project.Name.LocalName != "Project")
            throw new InvalidOperationException("В Directory.Packages.props ожидается корневой элемент Project.");
        var ns = project.Name.Namespace;
        var entries = project.Descendants(ns + "PackageVersion")
            .Where(item => item.Attributes().Any(a => a.Name.LocalName is "Include" or "Update"
                && a.Value.Equals(package, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (entries.Length == 0)
        {
            var item = new XElement(ns + "PackageVersion", new XAttribute("Include", package),
                new XAttribute("Version", goal.Original));
            var markers = project.Nodes().OfType<XComment>().Where(c => c.Value.Trim() == Marker).ToArray();
            if (markers.Length == 0)
            {
                var group = new XElement(ns + "ItemGroup", "\n    ", item, "\n  ");
                project.Add("\n  ", new XComment($" {Marker} "), "\n  ", group, "\n");
            }
            else
            {
                var group = markers[0].ElementsAfterSelf().FirstOrDefault();
                if (markers.Length != 1 || group?.Name != ns + "ItemGroup" || group.Attribute("Condition") != null)
                    throw new InvalidOperationException("Проверьте секцию закреплённых версий в Directory.Packages.props.");
                if (group.LastNode is XText tail && string.IsNullOrWhiteSpace(tail.Value))
                    tail.AddBeforeSelf("\n    ", item);
                else
                    group.Add("\n    ", item, "\n  ");
            }
        }
        else
        {
            var entry = entries[0];
            var version = entry.Attribute("Version");
            if (entries.Length != 1 || entry.Attribute("Include") == null ||
                entry.AncestorsAndSelf().Any(e => e.Attribute("Condition") != null) ||
                version == null || !NuGetVersion.TryParse(version.Value, out var current))
                throw new InvalidOperationException($"Для {package} требуется ручная проверка существующих записей PackageVersion.");
            if (current.CompareTo(goal) >= 0) return null;
            version.Value = goal.Original;
        }

        var result = document.ToString(SaveOptions.DisableFormatting);
        if (document.Declaration != null) result = document.Declaration + result;
        return result.ReplaceLineEndings(text.Contains("\r\n") ? "\r\n" : "\n");
    }
}
