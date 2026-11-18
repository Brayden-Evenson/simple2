$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    foreach ($entry in @(
        @{ Path = 'src/Simple2.Client/Simple2.Client.csproj'; Folder = 'src' },
        @{ Path = 'tests/Simple2.Client.Tests/Simple2.Client.Tests.csproj'; Folder = 'tests' }
    )) {
        if (Test-Path $entry.Path) {
            & dotnet sln Simple2.slnx add $entry.Path --solution-folder $entry.Folder
            if ($LASTEXITCODE -ne 0) { throw 'Could not register the frontend project.' }
        }
        else { Write-Host ('Not present yet: ' + $entry.Path) }
    }
}
finally { Pop-Location }
