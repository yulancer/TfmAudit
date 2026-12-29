using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NuGetTrace;
using TfmAudit.NuGet;
using static NuGetTrace.SolutionFiles;

Console.OutputEncoding = Encoding.UTF8;
const string defaultBranch = "PSBCORP-2556110";
const string pinUsage = "nuget-trace <пакет> <корень репозитория | --repos-root папка> --pin --target-version <версия> [--branch имя] [--dry-run] [--create-mr --milestone имя --label метка]";
const string usage = "nuget-trace <пакет> <папка | файл.sln | файл.slnx | --repos-root папка> [--target-version версия] [--output отчёт.html] [--build | --no-restore]";
if (args.Length < 2 || args[0] is "--help" or "-h")
{
    Console.WriteLine(usage);
    Console.WriteLine(pinUsage);
    Console.WriteLine("--create-mr запрашивает при публикации коммита создание MR в master с описанием «+semver: hotfix». Укажите --milestone и --label по имени.");
    Console.WriteLine("nuget-trace --refresh-report отчёт.html — создать обновлённую копию отчёта без Git и restore.");
    Console.WriteLine("--pin --dry-run показывает план по результатам restore во временной копии origin/master. Исходные репозитории не изменяются.");
    Console.WriteLine("--pin сбрасывает изменения и удаляет неотслеживаемые файлы при переходе на master, создаёт и публикует ветку с правкой Directory.Packages.props.");
    Console.WriteLine($"--branch задаёт имя ветки и префикс коммита для --pin. По умолчанию {defaultBranch}.");
    Console.WriteLine("--repos-root требует --target-version. По умолчанию удаляет изменения и неотслеживаемые файлы, обновляет master из origin.");
    Console.WriteLine("--repos-root с --no-restore читает локальные решения и project.assets.json без обновления репозиториев, восстановления и сборки.");
    Console.WriteLine("--target-version задаёт минимальную версию пакета, например 13.0.4.");
    Console.WriteLine("По умолчанию выполняется dotnet restore. --build добавляет сборку, --no-restore читает готовые данные.");
    return args.FirstOrDefault() is "--help" or "-h" ? 0 : 1;
}

try
{
    if (args[0] == "--refresh-report")
    {
        if (args.Length != 2) throw new ArgumentException("Укажите один файл после --refresh-report.");
        HtmlReport.Refresh(Path.GetFullPath(args[1]));
        return 0;
    }
    var package = args[0].Trim();
    if (!Regex.IsMatch(package, @"^[\w.-]+$"))
        throw new ArgumentException("Укажите идентификатор пакета NuGet.");
    var offline = false;
    var pin = false;
    var dryRun = false;
    var createMr = false;
    string? milestone = null;
    string? label = null;
    string? branch = null;
    var build = false;
    string? output = null;
    NuGetVersion? goal = null;
    string? root = null;
    string? input = null;
    for (var i = 1; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--pin" when !pin: pin = true; break;
            case "--dry-run" when !dryRun: dryRun = true; break;
            case "--create-mr" when !createMr: createMr = true; break;
            case "--milestone" when milestone == null: milestone = ReadMrValue(args, ref i); break;
            case "--label" when label == null: label = ReadMrValue(args, ref i); break;
            case "--create-mr" or "--milestone" or "--label":
                throw new ArgumentException($"Укажите {args[i]} только один раз.");
            case "--branch" when branch == null && i + 1 < args.Length && !args[i + 1].StartsWith("-"):
                branch = args[++i];
                break;
            case "--branch": throw new ArgumentException("Укажите --branch один раз с именем ветки.");
            case "--repos-root" when root == null && i + 1 < args.Length: root = args[++i]; break;
            case "--no-restore": offline = true; break;
            case "--build": build = true; break;
            case "--target-version" when goal != null:
                throw new ArgumentException("Укажите --target-version только один раз.");
            case "--target-version" when i + 1 < args.Length:
                var value = args[++i].Trim();
                if (!Regex.IsMatch(value, @"^[0-9]+(\.[0-9]+){0,3}(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?(\+[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$")
                    || !NuGetVersion.TryParse(value, out goal))
                    throw new ArgumentException($"Некорректная целевая версия «{value}». Пример: 13.0.4.");
                break;
            case "--output" when i + 1 < args.Length: output = args[++i]; break;
            case var path when input == null && !path.StartsWith("--"): input = path; break;
            default: throw new ArgumentException($"Проверьте аргумент «{args[i]}».\n{usage}");
        }
    }
    if (offline && build) throw new ArgumentException("Выберите либо --build, либо --no-restore.");
    MergeRequestOptions? mr = null;
    if (createMr || milestone != null || label != null)
    {
        if (!pin || !createMr || milestone == null || label == null)
            throw new ArgumentException("Для создания MR укажите вместе --pin, --create-mr, --milestone <имя> и --label <метка>.");
        mr = new MergeRequestOptions(milestone, label);
    }
    if (pin)
    {
        if ((input == null) == (root == null) || !Directory.Exists(input ?? root) ||
            goal == null || offline || build || output != null)
            throw new ArgumentException(pinUsage);
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath((input ?? root)!));
        branch ??= defaultBranch;
        Repository.ValidateBranch(folder, branch);
        if (root == null)
        {
            Repository.Pin(folder, package, goal, branch, dryRun, mr);
            return 0;
        }

        var paths = Repository.Find(folder);
        var errors = 0;
        var changed = new List<string>();
        foreach (var path in paths)
        {
            Console.WriteLine($"Проверка {package} в {path}");
            try
            {
                if (Repository.Pin(path, package, goal, branch, dryRun, mr)) changed.Add(path);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"{path} — {error.Message}");
                errors++;
            }
        }
        if (dryRun)
            foreach (var path in changed) Console.WriteLine($"Будет изменён: {path}");
        Console.WriteLine($"Репозиториев: {paths.Length}. {(dryRun ? "К изменению" : "Опубликовано")}: {changed.Count}. Пропущено: {paths.Length - errors - changed.Count}. С ошибками: {errors}.");
        return errors == 0 ? 0 : 2;
    }
    if (dryRun) throw new ArgumentException("--dry-run доступен только с --pin.");
    if (branch != null) throw new ArgumentException("--branch доступен только с --pin.");

    if ((input == null) == (root == null)) throw new ArgumentException(usage);
    if (root != null && goal == null)
        throw new ArgumentException("Для --repos-root требуется --target-version.");

    var solution = input == null ? null : FindSolution(Path.GetFullPath(input));
    var directory = solution == null ? Path.GetFullPath(root!) : Path.GetDirectoryName(solution)!;
    output = Path.GetFullPath(output ?? Path.Combine(directory, $"nuget-trace-{package}.html"));
    if (!output.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        throw new ArgumentException("Для отчёта укажите файл с расширением .html.");

    if (goal != null) Console.WriteLine($"Минимальная версия {package} — {goal.Original}");
    object data;
    bool incomplete;
    if (solution != null)
    {
        var report = Analyze(solution, package, goal, offline, build);
        data = new { package, goal = goal?.Original, offline, report.solution, report.results, report.errors, report.found };
        incomplete = report.errors.Count > 0;
    }
    else
    {
        var repositories = Repository.Find(directory, output)
            .Select(path => new RepositoryReport(Path.GetFileName(path))).ToArray();
        if (offline)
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
                    try { report.solutions.Add(Analyze(file, package, goal, offline, build, path)); }
                    catch (Exception error) { report.AddError($"{Path.GetRelativePath(path, file)} — {error.Message}"); }
                }
                if (report.solutions.Count == 0 && report.errors.Count == 0)
                    report.AddError("Нет решений .sln или .slnx.");
            }
            catch (Exception error) { report.AddError(error.Message); }
        }
        data = new { package, goal = goal!.Original, offline, repositories };
        var failed = repositories.Count(r => r.errors.Count > 0 || r.solutions.Any(s => s.errors.Count > 0));
        Console.WriteLine($"Репозиториев: {repositories.Length}. С ошибками: {failed}.");
        incomplete = failed > 0;
    }

    HtmlReport.Write(output, JsonSerializer.SerializeToElement(data));
    return incomplete ? 2 : 0;
}
catch (Exception error)
{
    Console.Error.WriteLine($"Ошибка nuget-trace: {error.Message}");
    return 1;
}

static string ReadMrValue(string[] arguments, ref int index)
{
    var option = arguments[index];
    if (++index >= arguments.Length || arguments[index].StartsWith("--") ||
        string.IsNullOrWhiteSpace(arguments[index]) || arguments[index].Any(char.IsControl))
        throw new ArgumentException($"Для {option} требуется непустое имя в одну строку.");
    return arguments[index].Trim();
}

static SolutionReport Analyze(string solution, string package, NuGetVersion? goal, bool offline, bool build, string? repository = null)
{
    var directory = Path.GetDirectoryName(solution)!;
    var projects = Projects(solution);

    if (!offline)
    {
        RunDotnet(solution, "restore", repository != null ? new[] { "--force" } : Array.Empty<string>());
        if (build || projects.Any(path => !File.Exists(AssetsPath(path))))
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
            if (offline && !File.Exists(AssetsPath(path)))
                throw new FileNotFoundException("Нет obj/project.assets.json. В режиме --no-restore пакеты не восстанавливаются.");
            var assets = ReadAssets(path);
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

    Console.WriteLine($"Проверено проектов: {results.Count}/{projects.Length}. С пакетом: {found}.");
    return new SolutionReport(Path.GetRelativePath(repository ?? directory, solution), results, errors, found);
}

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
