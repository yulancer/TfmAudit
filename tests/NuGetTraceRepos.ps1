# Запуск в PowerShell 7 после сборки NuGetTrace. Все изменения Git ограничены тестовыми клонами.
$ErrorActionPreference = 'Stop'
$tool = Join-Path $PSScriptRoot '../src/NuGetTrace/bin/Debug/net6.0/nuget-trace.dll'
$work = Join-Path $PSScriptRoot "../artifacts/repos-$([guid]::NewGuid())"
$source = "$work/source"
$root = "$work/рабочие копии"
$clone = "$root/Service"
New-Item -ItemType Directory -Force "$source/src","$root/обычная папка","$work/feed","$work/package" | Out-Null
function Invoke-TestGit {
    git @args
    if ($LASTEXITCODE) { throw "Ошибка git $args" }
}

# Используем локальный пакет и изолированный кэш.
$env:NUGET_PACKAGES = "$work/cache"
$env:DOTNET_CLI_HOME = "$work/home"
$env:APPDATA = "$work/settings"
'<package><metadata><id>Trace.Sample</id><version>1.0.0</version><authors>Test</authors><description>Тест</description></metadata></package>' |
    Set-Content "$work/package/Trace.Sample.nuspec"
[IO.Compression.ZipFile]::CreateFromDirectory("$work/package","$work/feed/Trace.Sample.1.0.0.nupkg")
"<configuration><packageSources><clear/><add key='test' value='$work/feed'/></packageSources></configuration>" |
    Set-Content "$work/NuGet.Config"
Invoke-TestGit init -b master $source
'bin/
obj/' | Set-Content "$source/.gitignore"
$tfm = 'net' + (dotnet --version).Split('.')[0] + '.0'
"<Project Sdk='Microsoft.NET.Sdk'><PropertyGroup><TargetFramework>$tfm</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include='Trace.Sample' Version='1.0.0'/></ItemGroup></Project>" |
    Set-Content "$source/src/App.csproj"
dotnet new sln -n App -o "$source/src"
if ($LASTEXITCODE) { throw 'Ошибка создания решения.' }
$solution = (Get-ChildItem "$source/src/App.sln*").FullName
dotnet sln $solution add "$source/src/App.csproj"
if ($LASTEXITCODE) { throw 'Ошибка добавления проекта.' }
Invoke-TestGit -C $source add .
Invoke-TestGit -C $source -c user.name=Test -c user.email=test@example.org commit -m 'Создать проект'
Invoke-TestGit clone $source $clone
Invoke-TestGit -C $clone switch -c feature
'изменения' | Set-Content "$clone/src/App.csproj"
Invoke-TestGit -C $clone add .
'мусор' | Set-Content "$clone/trash"
'новое' | Set-Content "$source/new"
Invoke-TestGit -C $source add .
Invoke-TestGit -C $source -c user.name=Test -c user.email=test@example.org commit -m 'Обновить master'
Invoke-TestGit clone $source "$root/Bad"
Invoke-TestGit -C "$root/Bad" remote remove origin

dotnet $tool Trace.Sample --repos-root $root
if ($LASTEXITCODE -ne 1 -or !(Test-Path "$clone/trash")) { throw 'Очистка без целевой версии.' }
dotnet $tool Trace.Sample --repos-root $root --target-version 2.0
if ($LASTEXITCODE -ne 2) { throw 'Ожидался частичный отчёт.' }
if ((git -C $clone branch --show-current) -ne 'master' -or (git -C $clone status --porcelain) -or
    !(Test-Path "$clone/new") -or (git -C $clone rev-parse HEAD) -ne (git -C $source rev-parse HEAD)) {
    throw 'Рабочая копия не очищена или не обновлена.'
}
$html = Get-Content -Raw "$root/nuget-trace-Trace.Sample.html"
$data = [regex]::Match($html, '<script id="data" type="application/json">(.*?)</script>').Groups[1].Value | ConvertFrom-Json
if ($data.repositories.Count -ne 2 -or !$data.repositories[0].errors.Count -or
    $data.repositories[1].solutions[0].results[0].matches[0].status -ne 'below') {
    throw 'Неверная сводка репозиториев.'
}
Invoke-TestGit -C "$root/Bad" remote add origin $source
Invoke-TestGit -C "$root/Bad" switch -c feature
Invoke-TestGit -C "$root/Bad" branch -d master
dotnet $tool Trace.Sample --repos-root $root --target-version 1.0 --output "$work/result.html"
if ($LASTEXITCODE -ne 0 -or (git -C "$root/Bad" branch --show-current) -ne 'master' -or
    !(Test-Path "$work/result.html")) { throw 'Не удалось создать master из origin/master.' }
Write-Host 'Проверка репозиториев пройдена.'
exit 0
