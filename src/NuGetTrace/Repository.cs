using System.Diagnostics;
using System.Text;
using TfmAudit.NuGet;

namespace NuGetTrace;

internal static class Repository
{
    internal static string[] Find(string root, string output)
    {
        var paths = new DirectoryInfo(root).GetDirectories()
            .Where(dir => !dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .Select(dir => dir.FullName)
            .Where(path => Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git")))
            .OrderBy(path => path, TraceGraph.Paths).ToArray();
        if (paths.Length == 0) throw new ArgumentException($"В {root} нет дочерних репозиториев Git.");
        if (paths.Any(path => output.StartsWith(path + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
            throw new ArgumentException("Сохраните отчёт вне проверяемых репозиториев.");
        return paths;
    }

    private const string RemoteMaster = "refs/remotes/origin/master";
    private const string Branch = "PSBCORP-2556110";

    internal static void Pin(string path, string package, NuGetVersion goal)
    {
        CheckRoot(path);
        FindProps(path, "HEAD");
        var onMaster = Git(path, "branch", "--show-current").Trim() == "master";
        if (onMaster && Git(path, "status", "--porcelain").Length != 0)
            throw new InvalidOperationException("В master есть незакоммиченные изменения. Сохраните их перед запуском.");
        var reference = "refs/heads/" + Branch;
        if (Git(path, "branch", "--list", Branch).Length != 0 ||
            Git(path, "ls-remote", "--heads", "origin", reference).Length != 0)
            throw new InvalidOperationException($"Ветка {Branch} уже существует локально или в origin.");

        var hasMaster = FetchMaster(path);
        var file = FindProps(path, RemoteMaster);
        // Проверяем содержимое целевой ветки до сброса изменений и первого push.
        PackagePin.Edit(Git(path, "show", $"{RemoteMaster}:{file}"), package, goal);
        SwitchToMaster(path, hasMaster, !onMaster);
        var fullPath = Path.Combine(path, file);
        if (File.GetAttributes(fullPath).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"Файл {file} является ссылкой.");
        using var reader = new StreamReader(fullPath, new UTF8Encoding(false, true));
        var edited = PackagePin.Edit(reader.ReadToEnd(), package, goal);
        var encoding = reader.CurrentEncoding;
        reader.Close();

        Git(path, "switch", "-c", Branch);
        Git(path, "push", "--set-upstream", "origin", $"{reference}:{reference}");
        Console.WriteLine($"Ветка {Branch} опубликована в origin.");
        File.WriteAllText(fullPath, edited, encoding);
        var message = $"[{Branch}] повышена версия {package} до {goal.Original} для устранения уязвимостей";
        Git(path, "commit", "-m", message, "--only", "--", file);
        Git(path, "push", "origin", $"{reference}:{reference}");
        Console.WriteLine($"Опубликован коммит {Git(path, "rev-parse", "--short", "HEAD").Trim()} — {message}");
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
        return output;
    }
}
