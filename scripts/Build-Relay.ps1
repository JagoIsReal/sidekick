[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$localDotnet = Join-Path $root '.tools/dotnet/dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { (Get-Command dotnet -ErrorAction Stop).Source }
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
if (Test-Path -LiteralPath $localDotnet) {
    if (-not $env:DOTNET_CLI_HOME) { $env:DOTNET_CLI_HOME = Join-Path $root '.tools/cli' }
    if (-not $env:NUGET_PACKAGES) { $env:NUGET_PACKAGES = Join-Path $root '.tools/nuget' }
}

$project = Join-Path $root 'server/Sidekick.Relay.csproj'
$output = Join-Path $root 'artifacts/Sidekick-Relay-win-x64'
$staging = Join-Path $root 'server/bin/relay-publish'
& $dotnet restore $project --locked-mode --nologo
if ($LASTEXITCODE -ne 0) { throw 'Relay restore failed.' }
& $dotnet publish $project -c Release --no-restore --nologo -o $staging
if ($LASTEXITCODE -ne 0) { throw 'Relay publish failed.' }

# A previously started server can have credentials beside the executable.
# Always package an explicit list of build outputs.
New-Item -ItemType Directory -Force -Path $output | Out-Null
$payload = @('Sidekick.Relay.exe', 'LIRE-MOI.txt', 'Mot-de-passe.cmd') | ForEach-Object {
    $source = Join-Path $staging $_
    Copy-Item -LiteralPath $source -Destination $output -Force
    $source
}
Compress-Archive -LiteralPath $payload -DestinationPath "$output.zip" -Force
$hash = (Get-FileHash -LiteralPath "$output.zip" -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$output.zip.sha256", "$hash  Sidekick-Relay-win-x64.zip`n", (New-Object Text.UTF8Encoding($false)))
Write-Output "Relay package: $output.zip"
Write-Output "SHA256: $hash"
