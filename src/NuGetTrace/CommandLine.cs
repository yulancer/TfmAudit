using System.Text.RegularExpressions;
using TfmAudit.NuGet;

namespace NuGetTrace;

internal sealed class CommandLine
{
    private const string DefaultBranch = "PSBCORP-2556110";
    private const string PinUsage = "nuget-trace <пакет> <корень репозитория | --repos-root папка> --pin --target-version <версия> [--branch имя] [--dry-run] [--create-mr [--milestone имя] [--label метка]]";
    private const string Usage = "nuget-trace <пакет> <папка | файл.sln | файл.slnx | --repos-root папка> [--target-version версия] [--output отчёт.html] [--build | --no-restore]";

    private bool _offline;
    private bool _pin;
    private bool _dryRun;
    private bool _createMr;
    private string? _milestone;
    private string? _label;
    private string? _branch;
    private bool _build;
    private string? _output;
    private NuGetVersion? _goal;
    private string? _root;
    private string? _input;

    internal static int Run(string[] args)
    {
        if (args.Length < 2 || args[0] is "--help" or "-h")
        {
            ShowHelp();
            return args.FirstOrDefault() is "--help" or "-h" ? 0 : 1;
        }

        if (args[0] == "--refresh-report")
        {
            if (args.Length != 2) throw new ArgumentException("Укажите один файл после --refresh-report.");
            HtmlReport.Refresh(Path.GetFullPath(args[1]));
            return 0;
        }

        var package = args[0].Trim();
        if (!Regex.IsMatch(package, @"^[\w.-]+$"))
            throw new ArgumentException("Укажите идентификатор пакета NuGet.");
        var options = new CommandLine();
        options.Parse(args);
        return options.Execute(package);
    }

    private void Parse(string[] args)
    {
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pin" when !_pin: _pin = true; break;
                case "--dry-run" when !_dryRun: _dryRun = true; break;
                case "--create-mr" when !_createMr: _createMr = true; break;
                case "--milestone" when _milestone == null: _milestone = ReadMrValue(args, ref i); break;
                case "--label" when _label == null: _label = ReadMrValue(args, ref i); break;
                case "--create-mr" or "--milestone" or "--label":
                    throw new ArgumentException($"Укажите {args[i]} только один раз.");
                case "--branch" when _branch == null && i + 1 < args.Length && !args[i + 1].StartsWith("-"):
                    _branch = args[++i];
                    break;
                case "--branch": throw new ArgumentException("Укажите --branch один раз с именем ветки.");
                case "--repos-root" when _root == null && i + 1 < args.Length: _root = args[++i]; break;
                case "--no-restore": _offline = true; break;
                case "--build": _build = true; break;
                case "--target-version" when _goal != null:
                    throw new ArgumentException("Укажите --target-version только один раз.");
                case "--target-version" when i + 1 < args.Length:
                    _goal = ParseVersion(args[++i].Trim());
                    break;
                case "--output" when i + 1 < args.Length: _output = args[++i]; break;
                case var path when _input == null && !path.StartsWith("--"): _input = path; break;
                default: throw new ArgumentException($"Проверьте аргумент «{args[i]}».\n{Usage}");
            }
        }
    }

    private int Execute(string package)
    {
        if (_offline && _build) throw new ArgumentException("Выберите либо --build, либо --no-restore.");
        MergeRequestOptions? mr = null;
        if (_createMr || _milestone != null || _label != null)
        {
            if (!_pin || !_createMr)
                throw new ArgumentException("Для создания MR и указания его параметров нужны --pin и --create-mr.");
            mr = new MergeRequestOptions(_milestone, _label);
        }
        if (_pin)
        {
            if ((_input == null) == (_root == null) || !Directory.Exists(_input ?? _root) ||
                _goal == null || _offline || _build || _output != null)
                throw new ArgumentException(PinUsage);

            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath((_input ?? _root)!));
            var command = new PinCommand(package, _goal, _branch ?? DefaultBranch, _dryRun, mr);
            return command.Run(folder, _root != null);
        }

        if (_dryRun) throw new ArgumentException("--dry-run доступен только с --pin.");
        if (_branch != null) throw new ArgumentException("--branch доступен только с --pin.");

        if ((_input == null) == (_root == null)) throw new ArgumentException(Usage);
        if (_root != null && _goal == null)
            throw new ArgumentException("Для --repos-root требуется --target-version.");
        return new ReportCommand(package, _goal, _offline, _build).Run(_input, _root, _output);
    }

    private static NuGetVersion ParseVersion(string value)
    {
        if (!Regex.IsMatch(value, @"^[0-9]+(\.[0-9]+){0,3}(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?(\+[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$")
            || !NuGetVersion.TryParse(value, out var goal))
            throw new ArgumentException($"Некорректная целевая версия «{value}». Пример: 13.0.4.");
        return goal;
    }

    private static string ReadMrValue(string[] arguments, ref int index)
    {
        var option = arguments[index];
        if (++index >= arguments.Length || arguments[index].StartsWith("--") ||
            string.IsNullOrWhiteSpace(arguments[index]) || arguments[index].Any(char.IsControl))
            throw new ArgumentException($"Для {option} требуется непустое имя в одну строку.");
        return arguments[index].Trim();
    }

    private static void ShowHelp()
    {
        Console.WriteLine(Usage);
        Console.WriteLine(PinUsage);
        Console.WriteLine("--create-mr запрашивает при публикации коммита создание MR в master с описанием «+semver: hotfix». Параметры --milestone и --label необязательны и независимы.");
        Console.WriteLine("nuget-trace --refresh-report отчёт.html — создать обновлённую копию отчёта без Git и restore.");
        Console.WriteLine("--pin --dry-run показывает план по результатам restore во временной копии origin/master. Исходные репозитории не изменяются.");
        Console.WriteLine("--pin сбрасывает изменения и удаляет неотслеживаемые файлы при переходе на master, создаёт и публикует ветку с правкой Directory.Packages.props.");
        Console.WriteLine($"--branch задаёт имя ветки и префикс коммита для --pin. По умолчанию {DefaultBranch}.");
        Console.WriteLine("--repos-root требует --target-version. По умолчанию удаляет изменения и неотслеживаемые файлы, обновляет master из origin.");
        Console.WriteLine("--repos-root с --no-restore читает локальные решения и project.assets.json без обновления репозиториев, восстановления и сборки.");
        Console.WriteLine("--target-version задаёт минимальную версию пакета, например 13.0.4.");
        Console.WriteLine("По умолчанию выполняется dotnet restore. --build добавляет сборку, --no-restore читает готовые данные.");
    }
}
