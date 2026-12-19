param(
    [ValidateSet("win-x64","win-arm64")][string]$Runtime = "win-x64",
    [switch]$SkipTests
)
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
$project = "src/SBE1V1K.Flasher/SBE1V1K.Flasher.csproj"
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "Install .NET 8 SDK from https://dotnet.microsoft.com/download/dotnet/8.0"
}
if (-not $SkipTests) {
    dotnet run --project "tests/SBE1V1K.Core.Tests.csproj" -c Release
    if ($LASTEXITCODE -ne 0) { throw "Core tests failed. Build aborted." }
}
dotnet publish $project -c Release -r $Runtime --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false -p:PublishTrimmed=false -o "dist/$Runtime"
if ($LASTEXITCODE -ne 0) { throw "Publish failed." }
Write-Host "Published: dist/$Runtime/SBE1V1K.Flasher.exe"
