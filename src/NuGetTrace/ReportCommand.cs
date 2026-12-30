using System.Text.Json;
using TfmAudit.NuGet;
using static NuGetTrace.SolutionFiles;

namespace NuGetTrace;

internal sealed record ReportCommand(string Package, NuGetVersion? Goal, bool Offline, bool Build)
{
    internal int Run(string? input, string? root, string? output)
    {
        var solution = input == null ? null : FindSolution(Path.GetFullPath(input));
        var directory = solution == null ? Path.GetFullPath(root!) : Path.GetDirectoryName(solution)!;
        output = Path.GetFullPath(output ?? Path.Combine(directory, $"nuget-trace-{Package}.html"));
        if (!output.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Для отчёта укажите файл с расширением .html.");

        if (Goal != null) Console.WriteLine($"Минимальная версия {Package} — {Goal.Original}");
        if (solution == null) return AnalyzeRepositories(directory, output);

        var report = Analyze(solution);
        var data = new { package = Package, goal = Goal?.Original, offline = Offline, report.solution, report.results, report.errors, report.found };
        HtmlReport.Write(output, JsonSerializer.SerializeToElement(data));
        return report.errors.Count == 0 ? 0 : 2;
    }

    private int AnalyzeRepositories(string directory, string output)
    {
        var repositories = Repository.Find(directory, output)
            .Select(path => new RepositoryReport(Path.GetFileName(path))).ToArray();
        if (Offline)
            Console.WriteLine("Чтение локальных project.assets.json без обновления репозиториев и восстановления пакетов.");
        else
        {
            // Межпроектные ссылки могут вести в соседние рабочие копии.
            foreach (var report in repositories)
            {
                Console.WriteLine($"Обновление репозитория {report.name}");
                try { Repository.Update(Path.Combine(directory, report.name)); }
                catch (Exception error) { report.AddError(error.Message); }
            }
        }
        foreach (var report in repositories.Where(r => r.errors.Count == 0))
        {
            var path = Path.Combine(directory, report.name);
            Console.WriteLine($"Проверка репозитория {report.name}");
            try
            {
                foreach (var file in Repository.Solutions(path))
                {
                    try { report.solutions.Add(Analyze(file, path)); }
                    catch (Exception error) { report.AddError($"{Path.GetRelativePath(path, file)} — {error.Message}"); }
                }
                if (report.solutions.Count == 0 && report.errors.Count == 0)
                    report.AddError("Нет решений .sln или .slnx.");
            }
            catch (Exception error) { report.AddError(error.Message); }
        }
        var data = new { package = Package, goal = Goal!.Original, offline = Offline, repositories };
        var failed = repositories.Count(r => r.errors.Count > 0 || r.solutions.Any(s => s.errors.Count > 0));
        Console.WriteLine($"Репозиториев: {repositories.Length}. С ошибками: {failed}.");
        HtmlReport.Write(output, JsonSerializer.SerializeToElement(data));
        return failed == 0 ? 0 : 2;
    }

    private SolutionReport Analyze(string solution, string? repository = null)
    {
        var directory = Path.GetDirectoryName(solution)!;
        var projects = Projects(solution);

        if (!Offline)
        {
            RunDotnet(solution, "restore", repository != null ? new[] { "--force" } : Array.Empty<string>());
            if (Build || projects.Any(path => !File.Exists(AssetsPath(path))))
                RunDotnet(solution, "build", "--no-restore");
        }

        var results = new List<object>();
        var errors = new List<string>();
        var found = 0;
        foreach (var path in projects)
        {
            var name = Path.GetRelativePath(repository ?? directory, path);
            try
            {
                if (!File.Exists(path)) throw new FileNotFoundException("Файл проекта отсутствует.");
                if (Offline && !File.Exists(AssetsPath(path)))
                    throw new FileNotFoundException("Нет obj/project.assets.json. В режиме --no-restore пакеты не восстанавливаются.");
                var assets = ReadAssets(path);
                var matches = TraceGraph.Find(Package, path, assets, Goal).ToArray();
                if (matches.Length > 0) found++;
                var group = TraceGraph.Group(Path.GetFileNameWithoutExtension(path));
                results.Add(new { name, group, targets = assets.Targets.Keys, matches });
            }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                errors.Add($"{name} — {error.Message}");
                Console.Error.WriteLine(errors.Last());
            }
        }

        Console.WriteLine($"Проверено проектов: {results.Count}/{projects.Length}. С пакетом: {found}.");
        return new SolutionReport(Path.GetRelativePath(repository ?? directory, solution), results, errors, found);
    }
}

internal sealed record SolutionReport(string solution, List<object> results, List<string> errors, int found);
internal sealed record RepositoryReport(string name)
{
    internal void AddError(string message)
    {
        errors.Add(message);
        Console.Error.WriteLine($"{name} — {message}");
    }

    public List<SolutionReport> solutions { get; } = new();
    public List<string> errors { get; } = new();
}
