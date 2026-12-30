namespace NuGetTrace;

internal sealed record MergeRequestOptions(string? Milestone, string? Label)
{
    private const string Description = "+semver: hotfix";

    internal void PrintPlan(string branch)
    {
        Console.WriteLine($"MR {branch} → master, снять всех исполнителей (/unassign), описание «{Description}»" +
            (Milestone == null ? "" : $", milestone «{Milestone}»") +
            (Label == null ? "" : $", метка «{Label}»") + ".");
    }

    internal void AddPushOptions(List<string> push)
    {
        push.Add("--push-option=merge_request.create");
        push.Add("--push-option=merge_request.target=master");
        // GitLab преобразует литерал \n в перевод строки перед обработкой быстрой команды.
        push.Add($"--push-option=merge_request.description={Description}\\n/unassign");
        if (Milestone != null) push.Add($"--push-option=merge_request.milestone={Milestone}");
        if (Label != null) push.Add($"--push-option=merge_request.label={Label}");
    }
}
