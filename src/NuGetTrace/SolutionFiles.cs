using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using TfmAudit.Model;
using TfmAudit.NuGet;

namespace NuGetTrace;

internal static class SolutionFiles
{
    internal static string FindSolution(string path)
    {
        bool IsSolution(string file) => Path.GetExtension(file).ToLowerInvariant() is ".sln" or ".slnx";
        if (File.Exists(path) && IsSolution(path)) return path;
        if (!Directory.Exists(path)) throw new ArgumentException($"Решение не найдено: {path}");
        var files = Directory.EnumerateFiles(path).Where(IsSolution).ToArray();
        return files.Length switch
        {
            1 => files[0],
            0 => throw new ArgumentException($"В папке {path} нет .sln или .slnx."),
            _ => throw new ArgumentException("В папке несколько решений. Укажите путь к нужному файлу.")
        };
    }

    internal static string[] Projects(string solution)
    {
        var directory = Path.GetDirectoryName(solution)!;
        var projects = ReadProjects(solution).Select(path => Path.GetFullPath(path.Replace('\\', '/'), directory))
            .Where(path => Regex.IsMatch(path, @"\.(cs|fs|vb)proj$", RegexOptions.IgnoreCase))
            .Distinct(TraceGraph.Paths).OrderBy(path => path, TraceGraph.Paths).ToArray();
        if (projects.Length == 0) throw new InvalidDataException("В решении нет проектов C#, F# или Visual Basic.");
        return projects;
    }

    internal static string AssetsPath(string project) => Path.Combine(Path.GetDirectoryName(project)!, "obj", "project.assets.json");

    internal static AssetsFile ReadAssets(string path)
    {
        var assets = AssetsFileReader.Read(AssetsPath(path));
        if (assets.ProjectFilePath != null && !TraceGraph.Paths.Equals(Path.GetFullPath(assets.ProjectFilePath), path))
            throw new InvalidDataException("Файл project.assets.json принадлежит другому проекту.");
        if (assets.HasRestoreErrors) throw new InvalidDataException("NuGet записал ошибки восстановления в project.assets.json.");
        return assets;
    }

    internal static string[] BelowTarget(string folder, string props, string package, NuGetVersion goal)
    {
        var versions = new HashSet<string>();
        foreach (var solution in Repository.Solutions(folder))
        {
            var projects = Projects(solution);
            RunDotnet(solution, "restore", "--force");
            foreach (var project in projects)
            {
                var dir = new DirectoryInfo(Path.GetDirectoryName(project)!);
                while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Packages.props")))
                    dir = dir.Parent;
                if (dir == null || !TraceGraph.Paths.Equals(dir.FullName, Path.GetDirectoryName(props))) continue;
                foreach (var target in ReadAssets(project).Targets.Values)
                {
                    if (!target.LibrariesById.TryGetValue(package, out var hit) ||
                        !hit.Type.Equals("package", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!NuGetVersion.TryParse(hit.Version, out var version))
                        throw new InvalidDataException($"Не удалось определить версию {package} в {project}.");
                    if (version.CompareTo(goal) < 0) versions.Add(hit.Version);
                }
            }
        }
        return versions.ToArray();
    }

    private static IEnumerable<string> ReadProjects(string solution)
    {
        if (solution.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
            return XDocument.Load(solution).Descendants("Project").Select(element => (string?)element.Attribute("Path") ?? "");
        var pattern = new Regex(@"^\s*Project\s*\([^)]+\)\s*=\s*""[^""]*""\s*,\s*""([^""]+)""");
        return File.ReadLines(solution).Select(line => pattern.Match(line)).Where(match => match.Success)
            .Select(match => match.Groups[1].Value);
    }

    internal static void RunDotnet(string solution, string command, params string[] options)
    {
        Console.WriteLine($"Выполняется dotnet {command} для {solution}");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(solution)!,
            UseShellExecute = false,
            ArgumentList = { command, solution }
        };
        foreach (var option in options) start.ArgumentList.Add(option);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить dotnet.");
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"dotnet {command} завершился с кодом {process.ExitCode}.");
    }
}
