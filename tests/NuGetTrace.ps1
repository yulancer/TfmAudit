# Запуск из PowerShell 7 после dotnet build TfmAudit.sln.
$ErrorActionPreference = 'Stop'
$tool = Join-Path $PSScriptRoot '../src/NuGetTrace/bin/Debug/net6.0/nuget-trace.dll'
$work = Join-Path $PSScriptRoot '../artifacts/trace-tests'
$report = Join-Path $work 'trace.html'
New-Item -ItemType Directory -Force "$work/App/obj" | Out-Null
'<Project/>' | Set-Content "$work/App/App.csproj"
'Project("{123}") = "App", "App\App.csproj", "{456}"' | Set-Content "$work/Test.sln"
@'
{
  "targets": {
    "net8.0": {
      "Lib.A/1.0": {"type":"project","dependencies":{"Bridge":"2.0"}},
      "Bridge/2.1": {"type":"package","dependencies":{"test":"1.0"}},
      "Test/3.0": {"type":"package"}
    },
    "net8.0/win-x64": {"Test/3.1":{"type":"package"}},
    "net6.0": {"Test/1.0":{"type":"project"}}
  },
  "libraries": {"Lib.A/1.0":{"path":"../Lib/Lib.csproj","type":"project"}},
  "project": {
    "restore":{"frameworks":{"net8.0":{"projectReferences":{"../Lib/Lib.csproj":{}}}}},
    "frameworks":{"net8.0":{"dependencies":{"Test":{},"Bridge":{}}}}
  }
}
'@ | Set-Content "$work/App/obj/project.assets.json"

function Read-TraceReport {
    $html = Get-Content -Raw $report
    $json = [regex]::Match($html, '<script id="data" type="application/json">(.*?)</script>').Groups[1].Value
    return $json | ConvertFrom-Json
}

dotnet $tool TEST "$work/Test.sln" --no-restore --output $report
if ($LASTEXITCODE -ne 0) { throw 'Не удалось прочитать .sln.' }
$data = Read-TraceReport
$hits = $data.results[0].matches
if ($data.found -ne 1 -or $hits.Count -ne 2 -or ($hits.version -join ',') -ne '3.0,3.1' -or
    ($hits[0].roots -join ',') -ne 'Test,Bridge,Lib.A' -or
    ($hits[0].nodes | Where-Object id -eq Bridge).children[0] -cne 'Test') {
    throw 'Ошибка в версиях, корнях или связях графа.'
}

'<Solution><Project Path="App/App.csproj"/><Project Path="Missing.csproj"/></Solution>' | Set-Content "$work/Test.slnx"
dotnet $tool Absent "$work/Test.slnx" --no-restore --output $report
if ($LASTEXITCODE -ne 2) { throw 'Ожидался частичный отчёт.' }
$data = Read-TraceReport
if ($data.found -ne 0 -or $data.errors.Count -ne 1 -or $data.results.Count -ne 1) {
    throw 'Не удалось отделить пропущенный проект от проверенного.'
}
Write-Host 'Проверки NuGet Trace пройдены.'
exit 0
