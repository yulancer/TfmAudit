using System.Diagnostics;
using System.Text;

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

    internal static void Update(string path)
    {
        var top = Git(path, "rev-parse", "--show-toplevel").TrimEnd('\r', '\n');
        if (!TraceGraph.Paths.Equals(Path.GetFullPath(top), path))
            throw new InvalidOperationException("Корень рабочего дерева Git не совпадает с папкой репозитория.");

        const string remote = "refs/remotes/origin/master";
        Git(path, "fetch", "--no-tags", "origin", "+refs/heads/master:" + remote);
        var master = Git(path, "branch", "--list", "--format=%(refname)", "master").Trim();
        if (master.Length > 0 && Git(path, "rev-list", "--max-count=1", master, "--not", remote).Length > 0)
            throw new InvalidOperationException("В master есть локальные коммиты, отсутствующие в origin/master.");

        Git(path, "reset", "--hard", "HEAD");
        Git(path, "clean", "-fd");
        if (master.Length == 0)
            Git(path, "switch", "-c", "master", remote);
        else
        {
            Git(path, "switch", "master");
            Git(path, "merge", "--ff-only", remote);
        }
        Git(path, "clean", "-fd");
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
