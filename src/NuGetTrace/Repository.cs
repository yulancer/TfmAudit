using System.Diagnostics;
using System.Text;
using TfmAudit.NuGet;

namespace NuGetTrace;

internal sealed record MergeRequestOptions(string? Milestone, string? Label)
{
    internal const string Description = "+semver: hotfix";
}

internal static class Repository
{
    internal static string[] Find(string root, string? output = null)
    {
        var paths = new DirectoryInfo(root).GetDirectories()
            .Where(dir => !dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .Select(dir => dir.FullName)
            .Where(path => Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git")))
            .OrderBy(path => path, TraceGraph.Paths).ToArray();
        if (paths.Length == 0) throw new ArgumentException($"В {root} нет дочерних репозиториев Git.");
        if (output != null && paths.Any(path => output.StartsWith(path + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            throw new ArgumentException("Сохраните отчёт вне проверяемых репозиториев.");
        return paths;
    }

    private const string RemoteMaster = "refs/remotes/origin/master";

    internal static void ValidateBranch(string folder, string branch)
    {
        if (branch.Equals("master", StringComparison.OrdinalIgnoreCase) ||
            Git(folder, "check-ref-format", "--branch", branch).TrimEnd('\r', '\n') != branch)
            throw new ArgumentException($"Недопустимое имя новой ветки «{branch}».");
    }

    internal static bool Pin(string path, string package, NuGetVersion goal, string branch, bool dryRun,
        MergeRequestOptions? mr)
    {
        CheckRoot(path);
        FindProps(path, "HEAD");
        var plan = Plan(path, package, goal);
        if (plan == null) return false;
        var (revision, file, versions) = plan.Value;
        var onMaster = Git(path, "branch", "--show-current").Trim() == "master";
        if (onMaster && Git(path, "--no-optional-locks", "status", "--porcelain").Length != 0)
            throw new InvalidOperationException("В master есть незакоммиченные изменения. Сохраните их перед запуском.");
        var reference = "refs/heads/" + branch;
        if (Git(path, "branch", "--list", branch).Length != 0 ||
            Git(path, "ls-remote", "--heads", "origin", reference).Length != 0)
            throw new InvalidOperationException($"Ветка {branch} уже существует локально или в origin.");

        Console.WriteLine($"План для {path}: {package} {string.Join(", ", versions)} → {goal}, {file}, ветка {branch}.");
        if (mr != null)
            Console.WriteLine($"MR {branch} → master, снять всех исполнителей (/unassign), описание «{MergeRequestOptions.Description}»" +
                (mr.Milestone == null ? "" : $", milestone «{mr.Milestone}»") +
                (mr.Label == null ? "" : $", метка «{mr.Label}»") + ".");
        if (dryRun) return true;

        var hasMaster = FetchMaster(path);
        if (Git(path, "rev-parse", RemoteMaster).Trim() != revision)
            throw new InvalidOperationException("Во время проверки изменился origin/master. Повторите запуск.");
        SwitchToMaster(path, hasMaster, !onMaster);
        var fullPath = Path.Combine(path, file);
        if (File.GetAttributes(fullPath).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"Файл {file} является ссылкой.");
        using var reader = new StreamReader(fullPath, new UTF8Encoding(false, true));
        var edited = PackagePin.Edit(reader.ReadToEnd(), package, goal)
            ?? throw new InvalidOperationException("После обновления версия уже не требует повышения.");
        var encoding = reader.CurrentEncoding;
        reader.Close();

        Git(path, "switch", "-c", branch);
        Git(path, "push", "--set-upstream", "origin", $"{reference}:{reference}");
        Console.WriteLine($"Ветка {branch} опубликована в origin.");
        File.WriteAllText(fullPath, edited, encoding);
        var message = $"[{branch}] повышена версия {package} до {goal.Original} для устранения уязвимостей";
        Git(path, "commit", "-m", message, "--only", "--", file);
        if (mr == null)
            Git(path, "push", "origin", $"{reference}:{reference}");
        else
        {
            var push = new List<string>
            {
                "push", "--push-option=merge_request.create", "--push-option=merge_request.target=master",
                // GitLab преобразует литерал \n в перевод строки перед обработкой быстрой команды.
                $"--push-option=merge_request.description={MergeRequestOptions.Description}\\n/unassign"
            };
            if (mr.Milestone != null) push.Add($"--push-option=merge_request.milestone={mr.Milestone}");
            if (mr.Label != null) push.Add($"--push-option=merge_request.label={mr.Label}");
            push.Add("origin");
            push.Add($"{reference}:{reference}");
            Git(path, push.ToArray());
            Console.WriteLine($"Запрос на создание MR для {branch} отправлен в GitLab.");
        }
        Console.WriteLine($"Опубликован коммит {Git(path, "rev-parse", "--short", "HEAD").Trim()} — {message}");
        return true;
    }

    private static (string Revision, string File, string[] Versions)? Plan(string path, string package, NuGetVersion goal)
    {
        var origin = Git(path, "remote", "get-url", "origin").TrimEnd('\r', '\n');
        if (!origin.Contains(':') && !Path.IsPathRooted(origin)) origin = Path.GetFullPath(origin, path);
        var temp = Path.Combine(Path.GetTempPath(), $"nuget-trace-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            // FETCH_HEAD и результаты restore остаются за пределами исходной рабочей копии.
            Git(temp, "init", "--quiet");
            // Повторно используем локальные объекты Git только для чтения.
            var objects = Git(path, "rev-parse", "--path-format=absolute", "--git-path", "objects").TrimEnd('\r', '\n');
            File.WriteAllText(Path.Combine(temp, ".git", "objects", "info", "alternates"), objects + "\n");
            Git(temp, "fetch", "--no-tags", "--", origin, "refs/heads/master");
            Git(temp, "checkout", "--detach", "FETCH_HEAD");
            var revision = Git(temp, "rev-parse", "HEAD").Trim();
            var file = FindProps(temp, "HEAD");
            var props = Path.Combine(temp, file);
            if (File.GetAttributes(props).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException($"Файл {file} является ссылкой.");
            var versions = SolutionFiles.BelowTarget(temp, props, package, goal);
            if (versions.Length == 0)
            {
                Console.WriteLine($"Пропущен {path}: нет версий {package} ниже {goal}.");
                return null;
            }
            if (PackagePin.Edit(File.ReadAllText(props), package, goal) == null)
                throw new InvalidOperationException($"В CPM уже задана версия не ниже {goal}, но восстановлена более ранняя версия {package}. Проверьте переопределения.");
            var master = Git(path, "branch", "--list", "--format=%(objectname)", "master").Trim();
            if (master.Length > 0 && Git(temp, "rev-list", "--max-count=1", master, "--not", revision).Length > 0)
                throw new InvalidOperationException("В master есть локальные коммиты, отсутствующие в origin/master.");
            return (revision, file, versions);
        }
        finally
        {
            if (OperatingSystem.IsWindows())
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var file in Directory.EnumerateFiles(temp, "*", options))
                    if (File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(temp, true);
        }
    }

    private static string FindProps(string path, string revision)
    {
        var files = Git(path, "ls-tree", "-r", "-z", "--name-only", revision)
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var props = files.Where(f => Path.GetFileName(f).Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase))
            .ToHashSet(TraceGraph.Paths);
        var matches = new HashSet<string>(TraceGraph.Paths);
        foreach (var solution in files.Where(f => Path.GetExtension(f).Equals(".sln", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(f).Equals(".slnx", StringComparison.OrdinalIgnoreCase)))
        {
            var start = solution.LastIndexOf('/') + 1;
            while (true)
            {
                if (props.TryGetValue(solution[..start] + "Directory.Packages.props", out var file))
                {
                    matches.Add(file);
                    break;
                }
                if (start == 0) break;
                start = solution.LastIndexOf('/', start - 2) + 1;
            }
        }
        if (matches.Count != 1)
            throw new InvalidOperationException($"В {revision} требуется решение .sln или .slnx с одним общим Directory.Packages.props. Найдено файлов CPM: {matches.Count}.");
        return matches.Single();
    }

    internal static void Update(string path)
    {
        CheckRoot(path);
        SwitchToMaster(path, FetchMaster(path), true);
    }

    private static void CheckRoot(string path)
    {
        var top = Git(path, "rev-parse", "--show-toplevel").TrimEnd('\r', '\n');
        if (!TraceGraph.Paths.Equals(Path.GetFullPath(top), path))
            throw new InvalidOperationException("Корень рабочего дерева Git не совпадает с папкой репозитория.");
    }

    private static bool FetchMaster(string path)
    {
        Git(path, "fetch", "--no-tags", "origin", "+refs/heads/master:" + RemoteMaster);
        var master = Git(path, "branch", "--list", "--format=%(refname)", "master").Trim();
        if (master.Length > 0 && Git(path, "rev-list", "--max-count=1", master, "--not", RemoteMaster).Length > 0)
            throw new InvalidOperationException("В master есть локальные коммиты, отсутствующие в origin/master.");
        return master.Length > 0;
    }

    private static void SwitchToMaster(string path, bool hasMaster, bool discard)
    {
        if (discard)
        {
            Git(path, "reset", "--hard", "HEAD");
            Git(path, "clean", "-fd");
        }
        if (!hasMaster)
            Git(path, "switch", "-c", "master", RemoteMaster);
        else
        {
            Git(path, "switch", "master");
            Git(path, "merge", "--ff-only", RemoteMaster);
        }
        if (discard) Git(path, "clean", "-fd");
    }

    internal static IEnumerable<string> Solutions(string path) =>
        Git(path, "ls-files", "-z", "--", ":(icase)*.sln", ":(icase)*.slnx")
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(file => Path.Combine(path, file));

    private static string Git(string path, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = path,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR" })
            start.Environment.Remove(key);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить Git.");
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        var message = error.GetAwaiter().GetResult().Trim();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Ошибка git {arguments[0]} ({process.ExitCode}). {message}");
        // GitLab возвращает ссылку на MR и предупреждения через stderr даже при успешном push.
        if (arguments[0] == "push")
            foreach (var line in message.Split('\n').Where(line => line.StartsWith("remote:", StringComparison.Ordinal)))
                Console.WriteLine(line.TrimEnd());
        return output;
    }
}
