using System.Xml.Linq;
using TfmAudit.NuGet;

namespace NuGetTrace;

internal static class PackagePin
{
    internal static string Edit(string text, string package, NuGetVersion goal)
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
            var group = new XElement(ns + "ItemGroup", "\n    ",
                new XElement(ns + "PackageVersion", new XAttribute("Include", package),
                    new XAttribute("Version", goal.Original)), "\n  ");
            project.Add("\n  ", new XComment(" pinned versions to fix vulnerabilities "), "\n  ", group, "\n");
        }
        else
        {
            var entry = entries[0];
            var version = entry.Attribute("Version");
            if (entries.Length != 1 || entry.Attribute("Include") == null ||
                entry.AncestorsAndSelf().Any(e => e.Attribute("Condition") != null) ||
                version == null || !NuGetVersion.TryParse(version.Value, out var current))
                throw new InvalidOperationException($"Для {package} требуется ручная проверка существующих записей PackageVersion.");
            if (current.CompareTo(goal) >= 0)
                throw new InvalidOperationException($"Версия {package} уже равна {current} и не требует повышения до {goal}.");
            version.Value = goal.Original;
        }

        var result = document.ToString(SaveOptions.DisableFormatting);
        if (document.Declaration != null) result = document.Declaration + result;
        return result.ReplaceLineEndings(text.Contains("\r\n") ? "\r\n" : "\n");
    }
}
