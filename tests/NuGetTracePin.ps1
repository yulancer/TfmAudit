# Запуск в PowerShell 7 после сборки NuGetTrace. В роли origin выступает локальный репозиторий.
$ErrorActionPreference = 'Stop'
$tool = Join-Path $PSScriptRoot '../src/NuGetTrace/bin/Debug/net6.0/nuget-trace.dll'
$work = Join-Path $PSScriptRoot "../artifacts/pin-$([guid]::NewGuid())"
$source = "$work/source"
$clone = "$work/рабочая копия"
$branch = 'PSBCORP-2556110'
$file = 'Directory.Packages.props'
function Invoke-TestGit {
    git -c user.name=Test -c user.email=test@example.org @args
    if ($LASTEXITCODE) { throw "Ошибка git $args" }
}
New-Item -ItemType Directory -Force "$source/src/App" | Out-Null
Invoke-TestGit init -b master $source
'<Solution />' | Set-Content "$source/src/App/App.slnx"
Invoke-TestGit -C $source add .
Invoke-TestGit -C $source commit -m 'Создать решение'
Invoke-TestGit clone $source $clone
Invoke-TestGit -C $clone config user.name Test
Invoke-TestGit -C $clone config user.email test@example.org
Invoke-TestGit -C $clone switch -c feature
'правки' | Set-Content "$clone/trash"
dotnet $tool Example.Core $clone --pin --target-version 2.3.4
if ($LASTEXITCODE -ne 1 -or !(Test-Path "$clone/trash")) { throw 'Очистка без CPM.' }

'<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup></Project>' |
    Set-Content "$source/$file"
Invoke-TestGit -C $source add .
Invoke-TestGit -C $source commit -m 'Включить CPM'
Invoke-TestGit -C $clone pull --ff-only origin master
'изменения' | Set-Content "$clone/$file"
Invoke-TestGit -C $clone add $file
'новое' | Set-Content "$source/new"
Invoke-TestGit -C $source add .
Invoke-TestGit -C $source commit -m 'Обновить master'
$master = Invoke-TestGit -C $source rev-parse master
dotnet $tool Example.Core $clone --pin --target-version 2.3.4
if ($LASTEXITCODE -or (Invoke-TestGit -C $clone status --porcelain) -or
    (Invoke-TestGit -C $clone branch --show-current) -ne $branch -or
    (Invoke-TestGit -C $clone rev-parse master) -ne $master) { throw 'Ошибка подготовки ветки.' }
$history = @(Invoke-TestGit -C $source reflog show --format=%H $branch)
if ($history.Count -ne 2 -or $history[1] -ne $master -or
    $history[0] -ne (Invoke-TestGit -C $clone rev-parse HEAD) -or
    (Invoke-TestGit -C $source diff --name-only master $branch) -ne $file) { throw 'Ошибка публикации ветки.' }
if ((Invoke-TestGit -C $source log -1 --format=%s $branch) -cne
    "[$branch] повышена версия Example.Core до 2.3.4 для устранения уязвимостей") { throw 'Неверное сообщение коммита.' }
$xml = (Invoke-TestGit -C $source show "${branch}:$file") -join "`n"
$entry = ([xml]$xml).Project.ItemGroup.PackageVersion
if (!$xml.Contains('<!-- pinned versions to fix vulnerabilities -->') -or
    $entry.Include -cne 'Example.Core' -or $entry.Version -ne '2.3.4') { throw 'Ошибка в файле CPM.' }
'сохранить' | Set-Content "$clone/trash"
dotnet $tool Example.Core $clone --pin --target-version 2.3.4
if ($LASTEXITCODE -ne 1 -or !(Test-Path "$clone/trash")) { throw 'Повторный запуск затронул рабочие файлы.' }

# Независимая пара репозиториев для запуска из master с существующей записью.
$second = "$work/second"
Invoke-TestGit clone --single-branch -b master $source $second
'<Project><ItemGroup><PackageVersion Include="Newtonsoft.Json" Version="13.0.2" /></ItemGroup></Project>' |
    Set-Content "$second/$file"
Invoke-TestGit -C $second commit -am 'Добавить версию пакета'
$copy = "$work/master"
Invoke-TestGit clone $second $copy
Invoke-TestGit -C $copy config user.name Test
Invoke-TestGit -C $copy config user.email test@example.org
dotnet $tool Newtonsoft.Json $copy --pin --target-version 13.0.1
if ($LASTEXITCODE -ne 1) { throw 'Допущено понижение версии.' }
dotnet $tool Newtonsoft.Json $copy --pin --target-version 13.0.4
if ($LASTEXITCODE) { throw 'Ошибка повышения версии из master.' }
$items = ([xml](Get-Content -Raw "$copy/$file")).SelectNodes('//PackageVersion')
if ($items.Count -ne 1 -or $items[0].Version -ne '13.0.4') { throw 'Неверное обновление записи.' }
Write-Output 'Проверки закрепления пакетов пройдены.'
