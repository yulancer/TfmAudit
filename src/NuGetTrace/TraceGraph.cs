using TfmAudit.Model;
using TfmAudit.NuGet;

namespace NuGetTrace;

internal static class TraceGraph
{
    internal static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static string Group(string id) =>
        id.StartsWith("Rbp.", StringComparison.OrdinalIgnoreCase) ? "Rbp" :
        id.StartsWith("Psb.", StringComparison.OrdinalIgnoreCase) ? "Psb" : "external";

    internal static IEnumerable<object> Find(string package, string project, AssetsFile assets, NuGetVersion? goal)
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
            var status = goal == null ? "unset" :
                !NuGetVersion.TryParse(hit.Version, out var current) ? "unknown" :
                current.CompareTo(goal) switch { < 0 => "below", 0 => "equal", _ => "above" };

            // Учитываем только ветви, которые действительно достижимы из прямых ссылок.
            var reachable = new HashSet<TargetLibrary>();
            foreach (var root in roots) queue.Enqueue(libraries[root]);
            while (queue.TryDequeue(out var node))
            {
                if (!reachable.Add(node) || node == hit) continue;
                foreach (var id in node.Dependencies.Keys)
                    if (libraries.TryGetValue(id, out var next) && relevant.Contains(next)) queue.Enqueue(next);
            }

            var actions = FindActions(hit, parents, reachable, roots.ToHashSet()).ToArray();
            var nodes = relevant.Select(node => new
            {
                id = node.Id,
                version = node.Version,
                project = node.IsProject,
                group = Group(node.Id),
                children = node.Dependencies.Keys.Select(id => libraries.GetValueOrDefault(id))
                    .Where(next => next != null && relevant.Contains(next)).Select(next => next!.Id)
                    .OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray()
            }).ToArray();
            yield return new { target = target.Alias, id = hit.Id, version = hit.Version, status, actions, roots, nodes };
        }
    }

    // На каждом пути ищем ближайший к пакету внутренний компонент. Через сторонние
    // библиотеки идём дальше, до места, где можно изменить прямую ссылку.
    private static IEnumerable<object> FindActions(TargetLibrary hit, ILookup<string, TargetLibrary> parents,
        HashSet<TargetLibrary> reachable, HashSet<string> roots)
    {
        var seen = new HashSet<TargetLibrary> { hit };
        var pending = new Queue<TargetLibrary>();
        pending.Enqueue(hit);
        while (pending.TryDequeue(out var dependency))
        {
            if (roots.Contains(dependency.Id))
                yield return new { group = dependency == hit ? "self" : "external", dependency = dependency.Id };
            foreach (var parent in parents[dependency.Id])
            {
                if (!reachable.Contains(parent) || parent == hit) continue;
                var group = Group(parent.Id);
                if (group != "external")
                    yield return new { group, owner = parent.Id, version = parent.Version, dependency = dependency.Id };
                else if (seen.Add(parent))
                    pending.Enqueue(parent);
            }
        }
    }
}
