# Собирает VoltDrop, прогоняет автотесты и раскладывает результат по папкам.
# Если сборка или тесты не прошли, папки результата остаются прежними.
$ErrorActionPreference = 'Stop'
$src = $PSScriptRoot
# В рабочей папке src результат кладётся в корень проекта, в клоне репозитория — в dist.
$workspace = (Split-Path $src -Leaf) -eq 'src'
$root = if ($workspace) { Split-Path $src -Parent } else { Join-Path $src 'dist' }

$dotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) { $dotnet = 'dotnet' } else { $env:DOTNET_ROOT = Split-Path $dotnet }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

$tests = Join-Path $src 'VoltDrop.Tests'
& $dotnet build "$tests\VoltDrop.Tests.csproj" -c Release -v q -nologo
if ($LASTEXITCODE) { throw 'Тесты не собрались.' }
& "$tests\bin\Release\net8.0-windows\VoltDrop.Tests.exe"
if ($LASTEXITCODE) { throw 'Тесты не прошли.' }

$out = Join-Path $src 'VoltDrop\bin\publish'
if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
& $dotnet publish "$src\VoltDrop\VoltDrop.csproj" -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:DebugType=none -o $out -v q -nologo
if ($LASTEXITCODE -or -not (Test-Path -LiteralPath "$out\VoltDrop.exe")) { throw 'Приложение не собралось.' }

function Reset-Folder([string]$path) {
    New-Item -ItemType Directory -Force -Path $path | Out-Null
    Get-ChildItem -LiteralPath $path -Force | Remove-Item -Recurse -Force
}

$app = Join-Path $root 'VoltDrop'
# Если там уже лежит точно такой же exe, не трогаем его: он может быть запущен, и Windows не даст его заменить.
$current = @(Get-ChildItem -LiteralPath $app -Force -ErrorAction SilentlyContinue)
$same = $current.Count -eq 1 -and $current[0].Name -eq 'VoltDrop.exe' -and
    (Get-FileHash -LiteralPath $current[0].FullName).Hash -eq (Get-FileHash -LiteralPath "$out\VoltDrop.exe").Hash
if (-not $same) {
    Reset-Folder $app
    Copy-Item -LiteralPath "$out\VoltDrop.exe" -Destination $app
}

if (-not $workspace) {
    Write-Host "Приложение: $app\VoltDrop.exe"
    exit 0
}

$sources = Join-Path $root 'Исходники'
Reset-Folder $sources
& robocopy $src $sources /E /XD bin obj dist .git .vs .idea node_modules /XF *.user .env *.pem *.key *.pfx *.sig /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw 'Исходники не скопировались.' }

Write-Host "Приложение: $app\VoltDrop.exe"
Write-Host "Исходники:  $sources"
exit 0
