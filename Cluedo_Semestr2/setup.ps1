# Creates the Cluedo solution (5 projects) and copies the ready code.
# Run from the folder that contains this script:
#   powershell -ExecutionPolicy Bypass -File .\setup.ps1
# Requires: .NET SDK + MAUI workload (comes with Visual Studio).

$ErrorActionPreference = "Stop"
$src  = Join-Path $PSScriptRoot "projects"
$root = Join-Path $PSScriptRoot "Cluedo"

New-Item -ItemType Directory -Force $root | Out-Null
Set-Location $root

dotnet new sln -n Cluedo
dotnet new classlib -n Cluedo.Shared
dotnet new console  -n Cluedo.Server
dotnet new maui     -n Cluedo.Client
dotnet new mstest   -n Cluedo.Server.UnitTests
dotnet new gitignore

dotnet sln add Cluedo.Shared/Cluedo.Shared.csproj
dotnet sln add Cluedo.Server/Cluedo.Server.csproj
dotnet sln add Cluedo.Client/Cluedo.Client.csproj
dotnet sln add Cluedo.Server.UnitTests/Cluedo.Server.UnitTests.csproj

dotnet add Cluedo.Server/Cluedo.Server.csproj reference Cluedo.Shared/Cluedo.Shared.csproj
dotnet add Cluedo.Client/Cluedo.Client.csproj reference Cluedo.Shared/Cluedo.Shared.csproj
dotnet add Cluedo.Server.UnitTests/Cluedo.Server.UnitTests.csproj reference Cluedo.Server/Cluedo.Server.csproj
dotnet add Cluedo.Server.UnitTests/Cluedo.Server.UnitTests.csproj reference Cluedo.Shared/Cluedo.Shared.csproj

# Remove template stubs
Remove-Item -Force -ErrorAction SilentlyContinue "Cluedo.Shared/Class1.cs"
Remove-Item -Force -ErrorAction SilentlyContinue "Cluedo.Server.UnitTests/Test1.cs"
Remove-Item -Force -ErrorAction SilentlyContinue "Cluedo.Server.UnitTests/UnitTest1.cs"

# Copy ready sources over the templates
foreach ($p in "Cluedo.Shared", "Cluedo.Server", "Cluedo.Client", "Cluedo.Server.UnitTests") {
    Copy-Item "$src/$p/*" "$root/$p/" -Recurse -Force
}
Copy-Item "$PSScriptRoot/README.md" "$root/README.md" -Force

dotnet build Cluedo.Server.UnitTests/Cluedo.Server.UnitTests.csproj
dotnet test Cluedo.Server.UnitTests/Cluedo.Server.UnitTests.csproj

Write-Host ""
Write-Host "Done. Open the Cluedo solution file (Cluedo.sln or Cluedo.slnx) in Visual Studio." -ForegroundColor Green
Write-Host "Start Cluedo.Server first, then run Cluedo.Client (target: Windows Machine) 2-4 times."
