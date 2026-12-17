using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NuGetTrace;
using TfmAudit.Model;
using TfmAudit.NuGet;

Console.OutputEncoding = Encoding.UTF8;
const string usage = "nuget-trace <пакет> <папка | файл.sln | файл.slnx> [--target-version версия] [--output отчёт.html] [--build | --no-restore]";
if (args.Length < 2 || args[0] is "--help" or "-h")
{
    Console.WriteLine(usage);
    Console.WriteLine("--target-version задаёт минимальную версию пакета, например 13.0.4.");
    Console.WriteLine("По умолчанию выполняется dotnet restore. --build добавляет сборку, --no-restore читает готовые данные.");
    return args.FirstOrDefault() is "--help" or "-h" ? 0 : 1;
}

try
{
    var package = args[0].Trim();
    if (!Regex.IsMatch(package, @"^[\w.-]+$"))
        throw new ArgumentException("Укажите идентификатор пакета NuGet.");
    var offline = false;
    var build = false;
    string? output = null;
    NuGetVersion? goal = null;
    for (var i = 2; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--no-restore": offline = true; break;
            case "--build": build = true; break;
            case "--target-version" when i + 1 < args.Length:
                var value = args[++i].Trim();
                if (!Regex.IsMatch(value, @"^[0-9]+(\.[0-9]+){0,3}(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?(\+[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$")
                    || !NuGetVersion.TryParse(value, out goal))
                    throw new ArgumentException($"Некорректная целевая версия «{value}». Пример: 13.0.4.");
                break;
            case "--output" when i + 1 < args.Length: output = args[++i]; break;
            default: throw new ArgumentException($"Проверьте аргумент «{args[i]}».\n{usage}");
        }
    }
    if (offline && build) throw new ArgumentException("Выберите либо --build, либо --no-restore.");

    var solution = FindSolution(Path.GetFullPath(args[1]));
    var directory = Path.GetDirectoryName(solution)!;
    output = Path.GetFullPath(output ?? Path.Combine(directory, $"nuget-trace-{package}.html"));
    if (!output.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        throw new ArgumentException("Для отчёта укажите файл с расширением .html.");

    var projects = ReadProjects(solution).Select(path => Path.GetFullPath(path.Replace('\\', '/'), directory))
        .Where(path => Regex.IsMatch(path, @"\.(cs|fs|vb)proj$", RegexOptions.IgnoreCase))
        .Distinct(TraceGraph.Paths).OrderBy(path => path, TraceGraph.Paths).ToArray();
    if (projects.Length == 0) throw new InvalidDataException("В решении нет проектов C#, F# или Visual Basic.");

    if (!offline)
    {
        RunDotnet(solution, "restore");
        if (build || projects.Any(path => !File.Exists(AssetsPath(path))))
            RunDotnet(solution, "build", "--no-restore");
    }

    var results = new List<object>();
    var errors = new List<string>();
    var found = 0;
    foreach (var path in projects)
    {
        var name = Path.GetRelativePath(directory, path);
        try
        {
            if (!File.Exists(path)) throw new FileNotFoundException("Файл проекта отсутствует.");
            var assets = AssetsFileReader.Read(AssetsPath(path));
            if (assets.ProjectFilePath != null && !TraceGraph.Paths.Equals(Path.GetFullPath(assets.ProjectFilePath), path))
                throw new InvalidDataException("Файл project.assets.json принадлежит другому проекту.");
            if (assets.HasRestoreErrors) throw new InvalidDataException("NuGet записал ошибки восстановления в project.assets.json.");
            var matches = TraceGraph.Find(package, path, assets, goal).ToArray();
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

    var data = new { package, goal = goal?.Original, solution = Path.GetFileName(solution), offline, results, errors, found };
    using var reader = new StreamReader(typeof(TraceGraph).Assembly.GetManifestResourceStream("NuGetTrace.report.html")!);
    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
    File.WriteAllText(output, reader.ReadToEnd().Replace("/*DATA*/", JsonSerializer.Serialize(data)));
    Console.WriteLine($"Проверено проектов: {results.Count}/{projects.Length}. С пакетом: {found}. Отчёт: {output}");
    return errors.Count == 0 ? 0 : 2;
}
catch (Exception error)
{
    Console.Error.WriteLine($"Ошибка nuget-trace: {error.Message}");
    return 1;
}

static string AssetsPath(string project) => Path.Combine(Path.GetDirectoryName(project)!, "obj", "project.assets.json");

static string FindSolution(string path)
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

static IEnumerable<string> ReadProjects(string solution)
{
    if (solution.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
        return XDocument.Load(solution).Descendants("Project").Select(element => (string?)element.Attribute("Path") ?? "");
    var pattern = new Regex(@"^\s*Project\s*\([^)]+\)\s*=\s*""[^""]*""\s*,\s*""([^""]+)""");
    return File.ReadLines(solution).Select(line => pattern.Match(line)).Where(match => match.Success)
        .Select(match => match.Groups[1].Value);
}

static void RunDotnet(string solution, string command, params string[] options)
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
        throw new InvalidOperationException($"dotnet {command} завершился с кодом {process.ExitCode}. Отчёт не обновлён.");
}
