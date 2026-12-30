using System.Text;
using System.Xml.Linq;
using TfmAudit.NuGet;

namespace NuGetTrace;

internal static class PackagePin
{
    private const string Marker = "pinned versions to fix vulnerabilities";

    internal static string CheckedPath(string folder, string file)
    {
        var path = Path.Combine(folder, file);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"Файл {file} является ссылкой.");
        return path;
    }

    internal static (string Text, Encoding Encoding) Prepare(string path, string package, NuGetVersion goal)
    {
        using var reader = new StreamReader(path, new UTF8Encoding(false, true));
        var text = Edit(reader.ReadToEnd(), package, goal)
            ?? throw new InvalidOperationException($"В CPM уже задана версия не ниже {goal}. Проверьте переопределения {package}.");
        return (text, reader.CurrentEncoding);
    }

    private static string? Edit(string text, string package, NuGetVersion goal)
    {
        var document = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
        var project = document.Root!;
        if (project.Name.LocalName != "Project")
            throw new InvalidOperationException("В Directory.Packages.props ожидается корневой элемент Project.");
        var ns = project.Name.Namespace;
        var entries = project.Descendants(ns + "PackageVersion")
            .Where(item => item.Attributes().Any(a => a.Name.LocalName is "Include" or "Update"
                && a.Value.Equals(package, StringComparison.OrdinalIgnoreCase))).ToArray();
        var group = FindGroup(project);
        if (!NeedsUpdate(entries, project, package, goal)) return null;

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
        group ??= CreateGroup(project);
        if (item.Parent == null) Append(group, item);
        Sort(group);

        var result = document.ToString(SaveOptions.DisableFormatting);
        if (document.Declaration != null) result = document.Declaration + result;
        return result.ReplaceLineEndings(text.Contains("\r\n") ? "\r\n" : "\n");
    }

    private static XElement? FindGroup(XElement project)
    {
        var markers = project.Nodes().OfType<XComment>().Where(c => c.Value.Trim() == Marker).ToArray();
        var group = markers.FirstOrDefault()?.ElementsAfterSelf().FirstOrDefault();
        if (markers.Length > 1 || markers.Length == 1 &&
            (group?.Name != project.Name.Namespace + "ItemGroup" || group.Attribute("Condition") != null))
            throw new InvalidOperationException("Проверьте секцию закреплённых версий в Directory.Packages.props.");
        return group;
    }

    private static bool NeedsUpdate(XElement[] entries, XElement project, string package, NuGetVersion goal)
    {
        foreach (var entry in entries)
        {
            if (entry.Attribute("Include") == null || entry.Attribute("Update") != null ||
                entry.AncestorsAndSelf().Any(e => e.Attribute("Condition") != null) ||
                entry.Parent?.Parent != project || entry.Parent.Name != project.Name.Namespace + "ItemGroup" ||
                !NuGetVersion.TryParse((string?)entry.Attribute("Version"), out var current) ||
                entries.Length > 1 && (entry.Attributes().Count() != 2 || entry.Nodes().Any()))
                throw new InvalidOperationException($"Для {package} требуется ручная проверка существующих записей PackageVersion.");
            if (current.CompareTo(goal) > 0 || current.CompareTo(goal) == 0 && entries.Length == 1) return false;
        }
        return true;
    }

    private static XElement CreateGroup(XElement project)
    {
        var group = new XElement(project.Name.Namespace + "ItemGroup", "\n  ");
        project.Add("\n  ", new XComment($" {Marker} "), "\n  ", group, "\n");
        return group;
    }

    private static void Append(XElement group, XElement item)
    {
        if (group.LastNode is XText tail && string.IsNullOrWhiteSpace(tail.Value))
            tail.AddBeforeSelf("\n    ", item);
        else
            group.Add("\n    ", item, "\n  ");
    }

    private static void Sort(XElement group)
    {
        var slots = group.Elements(group.Name.Namespace + "PackageVersion")
            .Where(e => e.Attribute("Include") != null && e.Attribute("Condition") == null).ToArray();
        var sorted = slots.OrderBy(e => (string?)e.Attribute("Include"), StringComparer.OrdinalIgnoreCase)
            .Select(e => new XElement(e)).ToArray();
        for (var i = 0; i < slots.Length; i++) slots[i].ReplaceWith(sorted[i]);
    }
}
