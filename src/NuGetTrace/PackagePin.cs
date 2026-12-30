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
        var markers = project.Nodes().OfType<XComment>().Where(c => c.Value.Trim() == Marker).ToArray();
        var group = markers.FirstOrDefault()?.ElementsAfterSelf().FirstOrDefault();
        if (markers.Length > 1 || markers.Length == 1 &&
            (group?.Name != ns + "ItemGroup" || group.Attribute("Condition") != null))
            throw new InvalidOperationException("Проверьте секцию закреплённых версий в Directory.Packages.props.");

        foreach (var entry in entries)
        {
            if (entry.Attribute("Include") == null || entry.Attribute("Update") != null ||
                entry.AncestorsAndSelf().Any(e => e.Attribute("Condition") != null) ||
                entry.Parent?.Parent != project || entry.Parent.Name != ns + "ItemGroup" ||
                !NuGetVersion.TryParse((string?)entry.Attribute("Version"), out var current) ||
                entries.Length > 1 && (entry.Attributes().Count() != 2 || entry.Nodes().Any()))
                throw new InvalidOperationException($"Для {package} требуется ручная проверка существующих записей PackageVersion.");
            if (current.CompareTo(goal) > 0 || current.CompareTo(goal) == 0 && entries.Length == 1) return null;
        }

        var item = entries.FirstOrDefault(e => e.Parent == group) ?? entries.LastOrDefault()
            ?? new XElement(ns + "PackageVersion", new XAttribute("Include", package));
        item.SetAttributeValue("Version", goal.Original);
        // Отсоединяем переносимую запись вместе с удалением дублей, сохраняя её метаданные.
        foreach (var entry in entries)
        {
            if (entry == item && entry.Parent == group) continue;
            if (entry.PreviousNode is XText space && string.IsNullOrWhiteSpace(space.Value)) space.Remove();
            entry.Remove();
        }

        if (item.Parent == null)
        {
            if (group == null)
            {
                group = new XElement(ns + "ItemGroup", "\n  ");
                project.Add("\n  ", new XComment($" {Marker} "), "\n  ", group, "\n");
            }
            if (group.LastNode is XText tail && string.IsNullOrWhiteSpace(tail.Value))
                tail.AddBeforeSelf("\n    ", item);
            else
                group.Add("\n    ", item, "\n  ");
        }
        if (group != null && item.Parent == group)
        {
            var slots = group.Elements(ns + "PackageVersion")
                .Where(e => e.Attribute("Include") != null && e.Attribute("Condition") == null).ToArray();
            var sorted = slots.OrderBy(e => (string?)e.Attribute("Include"), StringComparer.OrdinalIgnoreCase)
                .Select(e => new XElement(e)).ToArray();
            for (var i = 0; i < slots.Length; i++) slots[i].ReplaceWith(sorted[i]);
        }

        var result = document.ToString(SaveOptions.DisableFormatting);
        if (document.Declaration != null) result = document.Declaration + result;
        return result.ReplaceLineEndings(text.Contains("\r\n") ? "\r\n" : "\n");
    }
}
