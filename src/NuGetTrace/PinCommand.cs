using TfmAudit.NuGet;
using static NuGetTrace.Repository;

namespace NuGetTrace;

internal sealed record PinCommand(string Package, NuGetVersion Goal, string Branch, bool DryRun, MergeRequestOptions? MergeRequest)
{
    private sealed record PinPlan(string Revision, string File, string[] Versions);

    internal int Run(string folder, bool multiple)
    {
        Repository.ValidateBranch(folder, Branch);
        if (!multiple)
        {
            Pin(folder);
            return 0;
        }

        var paths = Repository.Find(folder);
        var errors = 0;
        var changed = new List<string>();
        foreach (var path in paths)
        {
            Console.WriteLine($"Проверка {Package} в {path}");
            try
            {
                if (Pin(path)) changed.Add(path);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"{path} — {error.Message}");
                errors++;
            }
        }
        if (DryRun)
            foreach (var path in changed) Console.WriteLine($"Будет изменён: {path}");
        Console.WriteLine($"Репозиториев: {paths.Length}. {(DryRun ? "К изменению" : "Опубликовано")}: {changed.Count}. Пропущено: {paths.Length - errors - changed.Count}. С ошибками: {errors}.");
        return errors == 0 ? 0 : 2;
    }

    private bool Pin(string path)
    {
        CheckRoot(path);
        FindProps(path, "HEAD");
        var plan = WithMasterSnapshot(path, (temp, revision) => Plan(path, temp, revision));
        if (plan == null) return false;

        var onMaster = CheckBranch(path, Branch);
        Console.WriteLine($"План для {path}: {Package} {string.Join(", ", plan.Versions)} → {Goal}, {plan.File}, ветка {Branch}.");
        MergeRequest?.PrintPlan(Branch);
        if (DryRun) return true;

        PrepareMaster(path, plan.Revision, onMaster);
        Publish(path, plan.File);
        return true;
    }

    private PinPlan? Plan(string path, string temp, string revision)
    {
        var file = FindProps(temp, "HEAD");
        var props = PackagePin.CheckedPath(temp, file);
        var versions = SolutionFiles.BelowTarget(temp, props, Package, Goal);
        if (versions.Length == 0)
        {
            Console.WriteLine($"Пропущен {path}: нет версий {Package} ниже {Goal}.");
            return null;
        }
        PackagePin.Prepare(props, Package, Goal);
        CheckMasterHistory(path, temp, revision);
        return new PinPlan(revision, file, versions);
    }

    private void Publish(string path, string file)
    {
        var reference = "refs/heads/" + Branch;
        var fullPath = PackagePin.CheckedPath(path, file);
        var (edited, encoding) = PackagePin.Prepare(fullPath, Package, Goal);

        Git(path, "switch", "-c", Branch);
        Git(path, "push", "--set-upstream", "origin", $"{reference}:{reference}");
        Console.WriteLine($"Ветка {Branch} опубликована в origin.");
        File.WriteAllText(fullPath, edited, encoding);
        var message = $"[{Branch}] повышена версия {Package} до {Goal.Original} для устранения уязвимостей";
        Git(path, "commit", "-m", message, "--only", "--", file);
        var push = new List<string> { "push" };
        MergeRequest?.AddPushOptions(push);
        push.Add("origin");
        push.Add($"{reference}:{reference}");
        Git(path, push.ToArray());
        if (MergeRequest != null)
            Console.WriteLine($"Запрос на создание MR для {Branch} отправлен в GitLab.");
        Console.WriteLine($"Опубликован коммит {Git(path, "rev-parse", "--short", "HEAD").Trim()} — {message}");
    }
}
