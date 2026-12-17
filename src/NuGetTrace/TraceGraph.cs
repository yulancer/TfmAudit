using TfmAudit.Model;

namespace NuGetTrace;

internal static class TraceGraph
{
    internal static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static IEnumerable<object> Find(string package, string project, AssetsFile assets)
    {
        foreach (var target in assets.Targets.Values)
        {
            var libraries = target.LibrariesById;
            if (!libraries.TryGetValue(package, out var hit) ||
                !hit.Type.Equals("package", StringComparison.OrdinalIgnoreCase)) continue;

            // Идём от искомого пакета к потребителям. Общие участки цепочек храним один раз.
            var parents = libraries.Values.SelectMany(parent => parent.Dependencies.Keys,
                (parent, child) => (parent, child)).ToLookup(edge => edge.child, edge => edge.parent,
                    StringComparer.OrdinalIgnoreCase);
            var relevant = new HashSet<TargetLibrary> { hit };
            var queue = new Queue<TargetLibrary>();
            queue.Enqueue(hit);
            while (queue.TryDequeue(out var child))
                foreach (var parent in parents[child.Id])
                    if (relevant.Add(parent)) queue.Enqueue(parent);

            assets.Frameworks.TryGetValue(target.Alias.Split('/')[0], out var framework);
            var directory = Path.GetDirectoryName(project)!;
            var references = framework?.ProjectReferencePaths
                .Select(path => Path.GetFullPath(path.Replace('\\', '/'), directory)).ToHashSet(Paths);

            bool IsRoot(TargetLibrary library)
            {
                if (framework == null) return false;
                if (!library.IsProject) return framework.Dependencies.ContainsKey(library.Id);
                if (assets.LibraryPaths.TryGetValue(library.Key, out var relative))
                    return references!.Contains(Path.GetFullPath(relative.Replace('\\', '/'), directory));
                return framework.ProjectReferenceNames.Contains(library.Id, StringComparer.OrdinalIgnoreCase);
            }

            var roots = relevant.Where(IsRoot).OrderByDescending(node => node == hit)
                .ThenBy(node => node.Id, StringComparer.OrdinalIgnoreCase).Select(node => node.Id).ToArray();
            var nodes = relevant.Select(node => new
            {
                id = node.Id,
                version = node.Version,
                project = node.IsProject,
                children = node.Dependencies.Keys.Select(id => libraries.GetValueOrDefault(id))
                    .Where(next => next != null && relevant.Contains(next)).Select(next => next!.Id)
                    .OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray()
            }).ToArray();
            yield return new { target = target.Alias, id = hit.Id, version = hit.Version, roots, nodes };
        }
    }
}
