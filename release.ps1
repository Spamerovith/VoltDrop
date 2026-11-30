# Выпускает новую версию: собирает, тестирует, подписывает exe и публикует релиз на GitHub.
# Перед запуском: подними <Version> в VoltDrop\VoltDrop.csproj, опиши изменения в release-notes.md и сделай коммит.
# Приватный ключ лежит вне репозитория. Если его потерять, у пользователей перестанут ставиться обновления.
param([string]$Key = (Join-Path $env:USERPROFILE '.voltdrop\release-key.pem'))

$ErrorActionPreference = 'Stop'
$src = $PSScriptRoot
$repo = 'Spamerovith/VoltDrop'
Set-Location -LiteralPath $src

if (-not (Test-Path -LiteralPath $Key)) { throw "Не найден ключ подписи: $Key" }
[xml]$project = Get-Content -LiteralPath "$src\VoltDrop\VoltDrop.csproj" -Encoding UTF8
$version = ([string]$project.Project.PropertyGroup.Version).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Неверная версия в VoltDrop.csproj: '$version'" }
$tag = "v$version"

if (git status --porcelain) { throw 'Есть изменения без коммита: релиз должен точно совпадать с кодом.' }
if ((git branch --show-current) -ne 'main') { throw 'Релизы выпускаются из ветки main.' }
$tags = @(gh release list --repo $repo --limit 1000 --json tagName | ConvertFrom-Json | ForEach-Object { $_.tagName })
if ($LASTEXITCODE) { throw 'Не удалось получить список релизов. Проверь интернет и вход в GitHub CLI.' }
if ($tags -contains $tag) { throw "Релиз $tag уже есть. Подними версию." }

& powershell -NoProfile -ExecutionPolicy Bypass -File "$src\build.ps1"
if ($LASTEXITCODE) { throw 'Сборка или тесты не прошли, релиз не создан.' }

# Подписываем копию, чтобы в папке приложения остался один exe.
$out = Join-Path $src 'VoltDrop\bin\release-assets'
if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
New-Item -ItemType Directory -Path $out | Out-Null
$exe = Join-Path $out 'VoltDrop.exe'
Copy-Item -LiteralPath "$src\VoltDrop\bin\publish\VoltDrop.exe" -Destination $exe
$local = Join-Path $env:USERPROFILE '.dotnet'
if (Test-Path -LiteralPath "$local\dotnet.exe") { $env:DOTNET_ROOT = $local }
& "$src\VoltDrop.Tests\bin\Release\net8.0-windows\VoltDrop.Tests.exe" --sign $exe $version $Key
if ($LASTEXITCODE -or -not (Test-Path -LiteralPath "$exe.sig")) { throw 'Не удалось подписать релиз.' }

git push origin main
if ($LASTEXITCODE) { throw 'Не удалось отправить код на GitHub.' }
# gh сначала загружает файлы в черновик и только потом публикует релиз: недокачанную версию никто не увидит.
gh release create $tag $exe "$exe.sig" --repo $repo --target (git rev-parse HEAD) --title "VoltDrop $version" --notes-file "$src\release-notes.md"
if ($LASTEXITCODE) { throw 'Не удалось создать релиз.' }
Write-Host "Готово: https://github.com/$repo/releases/tag/$tag"
exit 0
