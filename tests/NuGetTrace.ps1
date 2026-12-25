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

# Один пакет приходит напрямую, через две внутренние библиотеки и через стороннюю.
$demo = Join-Path $work 'groups'
New-Item -ItemType Directory -Force $demo | Out-Null
$solution = '<Solution>'
foreach ($name in 'Rbp.Service','Psb.Api','Worker') {
    $solution += "<Project Path='$name/$name.csproj'/>"
    New-Item -ItemType Directory -Force "$demo/$name/obj" | Out-Null
    '<Project/>' | Set-Content "$demo/$name/$name.csproj"
    $version = switch ($name) {
        'Rbp.Service' { '2.9.0' }
        'Psb.Api' { '2.10.0-rc.1' }
        'Worker' { '2.10.0' }
    }
    @"
{
  "targets": {
    "net8.0": {
      "Rbp.Hosting/1.2.0": {"dependencies":{"pSb.Logging":"1.0","Vendor.Client":"1.0"}},
      "pSb.Logging/1.1.0": {"dependencies":{"Vendor.Core":"1.0"}},
      "Vendor.Core/1.0.0": {"dependencies":{"Example.Json":"2.0"}},
      "Vendor.Client/1.0.0": {"dependencies":{"Example.Json":"2.0"}},
      "Example.Json/$version": {}
    },
    "net10.0": {"Example.Json/3.0.0":{}}
  },
  "project":{"frameworks":{
    "net8.0":{"dependencies":{"Rbp.Hosting":{},"Example.Json":{},"Vendor.Core":{}}},
    "net10.0":{"dependencies":{"Example.Json":{}}}
  }}
}
"@ | Set-Content "$demo/$name/obj/project.assets.json"
}
($solution + '</Solution>') | Set-Content "$demo/Groups.slnx"
dotnet $tool Example.Json $demo --no-restore --target-version 2.10.0
if ($LASTEXITCODE -ne 0) { throw 'Ошибка анализа целевой версии.' }
$report = Join-Path $demo 'nuget-trace-Example.Json.html'
$data = Read-TraceReport
if ($data.goal -ne '2.10.0' -or ($data.results.group | Sort-Object) -join ',' -ne 'external,Psb,Rbp') {
    throw 'Ошибка группировки проектов.'
}
foreach ($project in $data.results) {
    $match = $project.matches[0]
    $expected = if ($project.group -eq 'external') { 'equal' } else { 'below' }
    if ($match.status -ne $expected -or $project.matches[1].status -ne 'above' -or
        ($match.actions.group | Sort-Object) -join ',' -ne 'external,Psb,Rbp,self' -or
        ($match.actions | Where-Object group -eq Psb).dependency -ne 'Vendor.Core' -or
        ($match.actions | Where-Object group -eq Rbp).dependency -ne 'Vendor.Client') {
        throw "Ошибка выбора компонента для обновления в $($project.name)."
    }
}
# На разных платформах один проект может получить разные исправления пакета.
$report = Join-Path $work 'patch.html'
@'
{"targets":{"net6.0":{"Newtonsoft.Json/13.0.3":{}},"net8.0":{"Newtonsoft.Json/13.0.4":{}}}}
'@ | Set-Content "$work/App/obj/project.assets.json"
foreach ($goal in '13.0.4','3.0.4') {
    dotnet $tool Newtonsoft.Json "$work/Test.sln" --no-restore --target-version $goal --output $report
    if ($LASTEXITCODE) { throw "Ошибка запуска для цели $goal." }
    $data = Read-TraceReport
    $expected = if ($goal -eq '13.0.4') { 'below,equal' } else { 'above,above' }
    if ($data.goal -ne $goal -or ($data.results[0].matches.status -join ',') -ne $expected) {
        throw "Ошибка сравнения версий Newtonsoft.Json с $goal."
    }
}
Write-Host 'Проверки NuGet Trace пройдены.'
exit 0
