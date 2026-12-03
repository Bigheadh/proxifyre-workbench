$ErrorActionPreference = "Stop"

# 在 Windows PowerShell 下构建自包含单文件程序并集成 ProxiFyre v2.8.0 核心引擎
$RootDir = Split-Path -Parent $PSScriptRoot
$DistDir = Join-Path $RootDir "dist\ProxiFyreWorkbench"
$ZipOut = Join-Path $RootDir "dist\ProxiFyreWorkbench-win-x64.zip"
$PfUrl = "https://github.com/wiresock/proxifyre/releases/download/v2.8.0/ProxiFyre-v2.8.0-x64.zip"
$PfSha256 = "f4d727756cc05b9b2a46f4351db1dc14a3d93131bd4a2e493273e155033eaca0"

if (Test-Path $DistDir) { Remove-Item -Recurse -Force $DistDir }
if (Test-Path $ZipOut) { Remove-Item -Force $ZipOut }
New-Item -ItemType Directory -Force -Path (Join-Path $DistDir "ProxiFyre") | Out-Null

Write-Host "==> [1/3] 运行单元测试..."
dotnet test (Join-Path $RootDir "ProxiFyreWorkbench.sln") -c Release --nologo

Write-Host "==> [2/3] 发布 Windows x64 自包含程序..."
dotnet publish (Join-Path $RootDir "src\ProxiFyreWorkbench.App\ProxiFyreWorkbench.App.csproj") `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $DistDir

Write-Host "==> [3/3] 下载并校验 ProxiFyre v2.8.0 核心..."
$TempZip = Join-Path $env:TEMP "ProxiFyre-v2.8.0-x64.zip"
$TempExtract = Join-Path $env:TEMP ("pf-extract-" + [guid]::NewGuid().ToString("N"))
Invoke-WebRequest -Uri $PfUrl -OutFile $TempZip
$ActualHash = (Get-FileHash -Path $TempZip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($ActualHash -ne $PfSha256) {
    throw "ProxiFyre SHA-256 校验失败！期望: $PfSha256, 实际: $ActualHash"
}

Expand-Archive -Path $TempZip -DestinationPath $TempExtract -Force
$CoreFiles = @(
    "ProxiFyre.exe",
    "ProxiFyre.exe.config",
    "ProxiFyre.Configuration.dll",
    "socksify.dll",
    "Topshelf.dll",
    "NLog.dll",
    "NLog.config",
    "Newtonsoft.Json.dll"
)
foreach ($f in $CoreFiles) {
    Copy-Item (Join-Path $TempExtract $f) (Join-Path $DistDir "ProxiFyre\$f") -Force
}

Copy-Item (Join-Path $RootDir "LICENSE") (Join-Path $DistDir "LICENSE") -Force
Compress-Archive -Path $DistDir -DestinationPath $ZipOut -Force
Remove-Item -Force $TempZip -ErrorAction SilentlyContinue
Remove-Item -Recurse -Force $TempExtract -ErrorAction SilentlyContinue

Write-Host "打包完成: $ZipOut"
