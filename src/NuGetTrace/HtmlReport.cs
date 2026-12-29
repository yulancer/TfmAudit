using System.Globalization;
using System.Text.Json;
using static System.Net.WebUtility;

namespace NuGetTrace;

internal static class HtmlReport
{
    private const string DataTag = "<script id=\"data\" type=\"application/json\">";

    internal static void Refresh(string path)
    {
        var html = File.ReadAllText(path);
        var start = html.IndexOf(DataTag, StringComparison.Ordinal);
        var end = start < 0 ? -1 : html.IndexOf("</script>", start, StringComparison.OrdinalIgnoreCase);
        if (end < 0)
            throw new InvalidDataException("Нет встроенных данных NuGetTrace. Укажите исходный HTML-файл, записанный программой.");
        using var document = JsonDocument.Parse(html.AsMemory(start + DataTag.Length, end - start - DataTag.Length));
        var output = Path.ChangeExtension(path, "refreshed.html");
        Write(output, document.RootElement);
    }

    internal static void Write(string output, JsonElement data)
    {
        using var reader = new StreamReader(typeof(HtmlReport).Assembly.GetManifestResourceStream("NuGetTrace.report.html")!);
        var html = reader.ReadToEnd();
        var overview = data.TryGetProperty("repositories", out var repositories);
        html = html.Replace(" /*OVERVIEW*/", overview ? "" : " hidden")
            .Replace(" /*DETAIL*/", overview ? " hidden" : "");
        if (overview)
        {
            var names = StringComparer.Create(CultureInfo.GetCultureInfo("ru-RU"), true);
            var rows = repositories.EnumerateArray().Select(Summarize)
                .OrderBy(row => row.Status).ThenBy(row => row.Name, names).ToArray();
            var totals = $"Репозиториев — {rows.Length}　 Ниже цели — {rows.Count(r => r.Status == Status.Below)}　 С ошибками — {rows.Count(r => r.Error)}";
            var title = $"{data.GetProperty("package")} ≥ {data.GetProperty("goal")}";
            if (data.TryGetProperty("offline", out var offline) && offline.GetBoolean())
                totals += "　 Локальные данные без восстановления";
            html = html.Replace("<!--TITLE-->", HtmlEncode(title)).Replace("<!--TOTALS-->", totals)
                .Replace("<!--ROWS-->", string.Concat(rows.Select(row => row.Html)));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllText(output, html.Replace(DataTag + "/*DATA*/", DataTag + JsonSerializer.Serialize(data)));
        Console.WriteLine($"Отчёт: {output}");
    }

    private enum Status { Below, Error, Ok, Absent }

    private static (Status Status, string Name, bool Error, string Html) Summarize(JsonElement repo, int index)
    {
        var name = repo.GetProperty("name").GetString()!;
        var error = repo.GetProperty("errors").GetArrayLength() > 0;
        var solutions = repo.GetProperty("solutions");
        var found = new HashSet<string>();
        var below = new HashSet<string>();
        var versions = new HashSet<string>();
        foreach (var solution in solutions.EnumerateArray())
        {
            error |= solution.GetProperty("errors").GetArrayLength() > 0;
            foreach (var project in solution.GetProperty("results").EnumerateArray())
            foreach (var match in project.GetProperty("matches").EnumerateArray())
            {
                var projectName = project.GetProperty("name").GetString()!;
                found.Add(projectName);
                var state = match.GetProperty("status").GetString();
                error |= state == "unknown";
                if (state != "below") continue;
                below.Add(projectName);
                versions.Add(match.GetProperty("version").GetString()!);
            }
        }
        var status = below.Count > 0 ? Status.Below : error ? Status.Error : found.Count > 0 ? Status.Ok : Status.Absent;
        var label = status switch
        {
            Status.Below => error ? "Обновить<div>Проверка неполная</div>" : "Обновить",
            Status.Error => "Проверка неполная",
            Status.Ok => "Цель достигнута",
            _ => "Нет пакета"
        };
        var warning = error || below.Count > 0 ? " class=\"warn\"" : "";
        var counts = solutions.GetArrayLength() == 0 ? "—" : $"{below.Count} / {found.Count}";
        var list = versions.Count == 0 ? "—" : HtmlEncode(string.Join(", ", versions));
        var html = $"<tr data-index=\"{index}\" data-status=\"{status.ToString().ToLowerInvariant()}\"{(error ? " data-error" : "")}>" +
            $"<td>{HtmlEncode(name)}</td><td{warning}>{label}</td><td>{list}</td><td>{counts}</td></tr>\n";
        return (status, name, error, html);
    }
}
