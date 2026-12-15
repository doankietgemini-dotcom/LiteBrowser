param(
    [Parameter(Mandatory = $false)]
    [string]$Version = "",
    [switch]$PublishGitHub,
    [string]$Notes = "Cập nhật LiteBrowser phiên bản mới (cải thiện hiệu năng và sửa lỗi)."
)

$ErrorActionPreference = "Stop"
$root = "D:\03_Du-An\LiteBrowser"
$csproj = "$root\src\LiteBrowser.csproj"
$iss = "$root\Installer\LiteBrowserSetup.iss"
$repo = "doankietgemini-dotcom/LiteBrowser"

$iscc = "C:\Users\kiet\AppData\Local\Programs\Inno Setup 6\ISCC.exe"
if (-not (Test-Path $iscc)) { $iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" }
$gh = "C:\Program Files\GitHub CLI\gh.exe"

if ([string]::IsNullOrWhiteSpace($Version)) {
    if ((Get-Content $csproj -Raw) -match '<Version>([^<]+)</Version>') {
        $Version = $Matches[1]
    } else {
        $Version = "1.0.0"
    }
} else {
    Write-Host ">>> Cap nhat phien ban len v$Version..." -ForegroundColor Cyan
    (Get-Content $csproj -Raw) -replace '<Version>[^<]+</Version>', "<Version>$Version</Version>" | Set-Content $csproj -Encoding UTF8 -NoNewline
    (Get-Content $iss -Raw) -replace '#define MyAppVersion "[^"]+"', "#define MyAppVersion `"$Version`"" | Set-Content $iss -Encoding UTF8 -NoNewline
}

Write-Host ">>> Dong LiteBrowser neu dang chay..." -ForegroundColor Yellow
$running = Get-Process LiteBrowser -ErrorAction SilentlyContinue
if ($running) {
    foreach ($p in $running) { $null = $p.CloseMainWindow() }
    Start-Sleep -Seconds 2
    Get-Process LiteBrowser -ErrorAction SilentlyContinue | Stop-Process -Force
}

Write-Host ">>> Publish LiteBrowser.exe (Release win-x64)..." -ForegroundColor Cyan
Push-Location "$root\src"
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -o "$root\App"
if ($LASTEXITCODE -ne 0) { Pop-Location; exit $LASTEXITCODE }
Pop-Location
Remove-Item "$root\App\*.xml" -Force -ErrorAction SilentlyContinue

Write-Host ">>> Bien dich LiteBrowser_Setup.exe bang Inno Setup 6..." -ForegroundColor Cyan
& $iscc /Q $iss
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$outExe = "$root\Installer\LiteBrowser_Setup.exe"
$sizeMb = [math]::Round((Get-Item $outExe).Length / 1MB, 2)
Write-Host ""
Write-Host "=== BUILD HOAN TAT: v$Version ($sizeMb MB) ===" -ForegroundColor Green
Write-Host "File Setup: $outExe" -ForegroundColor Green

if ($PublishGitHub) {
    Write-Host ">>> Dang phat hanh v$Version len GitHub Releases ($repo)..." -ForegroundColor Cyan
    & $gh release create "v$Version" $outExe --repo $repo --title "LiteBrowser v$Version" --notes $Notes
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Write-Host "=== DA DANG LEN GITHUB RELEASES THANH CONG! ===" -ForegroundColor Green
}
