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
$env:NUGET_PACKAGES = "$work/cache"
$env:DOTNET_CLI_HOME = "$work/home"
$env:APPDATA = "$work/settings"
$env:TMP = $work
$env:TEMP = $work
New-Item -ItemType Directory "$work/feed" | Out-Null
function New-TestPackage($id, $version, $dependencies = '') {
    $dir = "$work/$id"
    New-Item -ItemType Directory $dir | Out-Null
    "<package><metadata><id>$id</id><version>$version</version><authors>Test</authors><description>Тест</description>$dependencies</metadata></package>" |
        Set-Content "$dir/$id.nuspec"
    [IO.Compression.ZipFile]::CreateFromDirectory($dir,"$work/feed/$id.$version.nupkg")
}
New-TestPackage Example.Core 1.0.0
New-TestPackage Newtonsoft.Json 13.0.2
New-TestPackage Example.Parent 1.0.0 '<dependencies><dependency id="Example.Core" version="1.0.0"/><dependency id="Newtonsoft.Json" version="13.0.2"/></dependencies>'
"<configuration><packageSources><clear/><add key='test' value='$work/feed'/></packageSources></configuration>" |
    Set-Content "$source/NuGet.Config"
$tfm = 'net' + (dotnet --version).Split('.')[0] + '.0'
"<Project Sdk='Microsoft.NET.Sdk'><PropertyGroup><TargetFramework>$tfm</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include='Example.Parent'/></ItemGroup></Project>" |
    Set-Content "$source/src/App/App.csproj"
'<Solution><Project Path="App.csproj" /></Solution>' | Set-Content "$source/src/App/App.slnx"
Invoke-TestGit -C $source add .
Invoke-TestGit -C $source commit -m 'Создать решение'
Invoke-TestGit clone $source $clone
Invoke-TestGit -C $clone config user.name Test
Invoke-TestGit -C $clone config user.email test@example.org
Invoke-TestGit -C $clone switch -c feature
'правки' | Set-Content "$clone/trash"
dotnet $tool Example.Core $clone --pin --target-version 2.3.4
if ($LASTEXITCODE -ne 1 -or !(Test-Path "$clone/trash")) { throw 'Очистка без CPM.' }

$cpm = '<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally><CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled></PropertyGroup><ItemGroup><PackageVersion Include="Example.Parent" Version="1.0.0" /></ItemGroup></Project>'
$cpm.Replace('</ItemGroup>', '<PackageVersion Include="Example.Core" Version="1.0.0" /></ItemGroup>') |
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
$props = [xml]$xml
$pinned = $props.SelectSingleNode('/Project/comment()[normalize-space(.)="pinned versions to fix vulnerabilities"]/following-sibling::*[1][self::ItemGroup]')
if (!$pinned -or $props.SelectNodes('//PackageVersion[@Include="Example.Core"]').Count -ne 1 -or
    !$pinned.SelectSingleNode('PackageVersion[@Include="Example.Core" and @Version="2.3.4"]') -or
    !$props.SelectSingleNode('/Project/ItemGroup[1]/PackageVersion[@Include="Example.Parent" and @Version="1.0.0"]')) {
    throw 'Пакет не перенесён в новую секцию или изменена соседняя запись.'
}
'сохранить' | Set-Content "$clone/trash"
dotnet $tool Example.Core $clone --pin --target-version 2.3.4
if ($LASTEXITCODE -ne 1 -or !(Test-Path "$clone/trash")) { throw 'Повторный запуск затронул рабочие файлы.' }

# Независимая пара репозиториев для запуска из master с существующей записью.
$second = "$work/second"
Invoke-TestGit clone --single-branch -b master $source $second
$cpm.Replace('</Project>', '<ItemGroup><PackageVersion Include="newtonsoft.json" Version="13.0.2" /></ItemGroup><!-- pinned versions to fix vulnerabilities --><ItemGroup><PackageVersion Include="Zeta" Version="1.0.0" /><PackageVersion Include="Newtonsoft.Json" Version="13.0.2" /><PackageVersion Include="alpha" Version="1.0.0" /></ItemGroup></Project>') |
    Set-Content "$second/$file"
Invoke-TestGit -C $second commit -am 'Добавить версию пакета'
$copy = "$work/master"
Invoke-TestGit clone $second $copy
Invoke-TestGit -C $copy config user.name Test
Invoke-TestGit -C $copy config user.email test@example.org
dotnet $tool Newtonsoft.Json $copy --pin --target-version 13.0.1
if ($LASTEXITCODE -or (Invoke-TestGit -C $copy branch --show-current) -ne 'master') { throw 'Допущено понижение версии.' }
dotnet $tool Newtonsoft.Json $copy --pin --target-version 13.0.4
if ($LASTEXITCODE) { throw 'Ошибка повышения версии из master.' }
$items = @(([xml](Get-Content -Raw "$copy/$file")).SelectNodes('//PackageVersion') | Where-Object Include -eq 'Newtonsoft.Json')
if ($items.Count -ne 1 -or $items[0].Version -ne '13.0.4') { throw 'Неверное обновление записи.' }
$root = "$work/группа"
$custom = 'fix/TEST-123'
New-Item -ItemType Directory "$root/обычная папка" -Force | Out-Null
foreach ($repo in @($source, $second)) {
    $target = Join-Path $root (Split-Path $repo -Leaf)
    Invoke-TestGit clone $repo $target
    Invoke-TestGit -C $target config user.name Test
    Invoke-TestGit -C $target config user.email test@example.org
}
Invoke-TestGit -C "$root/source" switch -c feature
'сохранить' | Set-Content "$root/source/trash"
$batch = @($tool, 'Example.Core', '--pin', '--repos-root', $root, '--target-version', '3.0.0')
dotnet @batch --branch 'bad..name'
if ($LASTEXITCODE -ne 1 -or !(Test-Path "$root/source/trash")) { throw 'Очистка при неверном имени ветки.' }
$before = Invoke-TestGit -C "$root/source" show-ref
$mr = @('--create-mr', '--milestone', 'Release_2027.02.21', '--label', 'alpha team')
dotnet @batch --milestone 'Release_2027.02.21'
if ($LASTEXITCODE -ne 1 -or !(Test-Path "$root/source/trash")) { throw 'Принят milestone без --create-mr.' }
$preview = dotnet @batch --branch $custom --dry-run @mr
if (($preview -match '^MR .*Release_2027\.02\.21.*alpha team').Count -ne 2) { throw "Неверный план MR: $preview" }
if ($LASTEXITCODE -or ($preview -match '^Будет изменён:').Count -ne 2 -or
    !(Test-Path "$root/source/trash") -or (Test-Path "$root/source/src/App/obj") -or
    (Compare-Object $before (Invoke-TestGit -C "$root/source" show-ref)) -or
    (Invoke-TestGit -C $source branch --list $custom)) { throw "Неверный предварительный просмотр: $preview" }
dotnet $tool Missing.Package "$root/source" --pin --target-version 3.0.0
if ($LASTEXITCODE -or !(Test-Path "$root/source/trash")) { throw 'Отсутствующий пакет вызвал изменения.' }
dotnet $tool Example.Core "$root/source" --pin --target-version 1.0.0
if ($LASTEXITCODE -or !(Test-Path "$root/source/trash")) { throw 'Целевая версия вызвала изменения.' }
# Локальный сервер записывает параметры каждого push в порядке получения.
foreach ($repo in @($source, $second)) {
    Invoke-TestGit -C $repo config receive.advertisePushOptions true
    $hook = @'
#!/bin/sh
printf '%s\n' "$GIT_PUSH_OPTION_COUNT" >> options.log
for option in "$GIT_PUSH_OPTION_0" "$GIT_PUSH_OPTION_1" "$GIT_PUSH_OPTION_2" "$GIT_PUSH_OPTION_3" "$GIT_PUSH_OPTION_4"; do
    if test -n "$option"; then printf '%s\n' "$option" >> options.log; fi
done
'@
    $hook.Replace("`r", '') | Set-Content -NoNewline -Encoding utf8NoBOM "$repo/.git/hooks/post-receive"
    if (!$IsWindows) { chmod +x "$repo/.git/hooks/post-receive" }
}
dotnet @batch --branch $custom @mr
if ($LASTEXITCODE) { throw 'Ошибка группового закрепления.' }
$result = [xml](Get-Content -Raw "$root/second/$file")
if ($result.SelectNodes('//comment()').Count -ne 1 -or
    $result.SelectNodes('//ItemGroup[PackageVersion[@Include="Newtonsoft.Json"]]/PackageVersion[@Include="Example.Core"]').Count -ne 1) {
    throw 'Второй пакет не добавлен в существующую секцию.'
}
if (($result.SelectNodes('//ItemGroup[PackageVersion[@Include="Example.Core"]]/PackageVersion').Include -join ',') -cne
    'alpha,Example.Core,Newtonsoft.Json,Zeta') { throw 'Неверный порядок закреплённых пакетов.' }
foreach ($repo in @($source, $second)) {
    $expected = @('0', '5', 'merge_request.create', 'merge_request.target=master',
        'merge_request.description=+semver: hotfix\n/unassign', 'merge_request.milestone=Release_2027.02.21',
        'merge_request.label=alpha team')
    if (((Get-Content "$repo/.git/options.log") -join '|') -cne ($expected -join '|')) {
        throw "Неверные параметры создания MR в $repo."
    }
    if ((Invoke-TestGit -C $repo log -1 --format=%s $custom) -cne
        "[$custom] повышена версия Example.Core до 3.0.0 для устранения уязвимостей") {
        throw "Ошибка публикации в $repo."
    }
}
foreach ($case in @(
    @{ Branch = 'mr-basic'; Options = @(); Extra = @() }
    @{ Branch = 'mr-milestone'; Options = @('--milestone','Release_2027.02.21'); Extra = @('merge_request.milestone=Release_2027.02.21') }
    @{ Branch = 'mr-label'; Options = @('--label','alpha'); Extra = @('merge_request.label=alpha') }
)) {
    $options = $case.Options
    dotnet $tool Example.Core "$root/source" --pin --target-version 3.0.0 --branch $case.Branch --create-mr @options
    $count = 3 + $case.Extra.Count
    $wanted = @('0', $count) + $expected[2..4] + $case.Extra
    if ($LASTEXITCODE -or ((Get-Content "$source/.git/options.log" -Tail $wanted.Count) -join '|') -cne ($wanted -join '|')) {
        throw "Неверные параметры MR для $($case.Branch)."
    }
}
Invoke-TestGit init -b master "$root/Bad"
dotnet @batch --branch fix/TEST-124
if ($LASTEXITCODE -ne 2 -or (Invoke-TestGit -C "$root/source" branch --show-current) -ne 'fix/TEST-124') {
    throw 'Ошибка одного репозитория прервала обработку остальных.'
}
Write-Output 'Проверки закрепления пакетов пройдены.'
