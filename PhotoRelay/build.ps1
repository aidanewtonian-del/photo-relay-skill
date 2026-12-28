$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    $env:NUGET_PACKAGES = (Join-Path $PSScriptRoot 'obj\packages')
    $package = Join-Path $PSScriptRoot 'lib\QRCoder.1.7.0.nupkg'
    New-Item -ItemType Directory -Path 'lib' -Force | Out-Null
    if (-not (Test-Path -LiteralPath $package)) {
        Invoke-WebRequest -Uri 'https://api.nuget.org/v3-flatcontainer/qrcoder/1.7.0/qrcoder.1.7.0.nupkg' -OutFile $package -UseBasicParsing
    }
    if ((Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ne 'B2CB124014C77F571458D418144109F0F44BB38F3A7220EC5EDAF02FEA336485') { throw 'Unexpected QRCoder package' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry('lib/netstandard2.1/QRCoder.dll'),(Join-Path $PSScriptRoot 'lib\QRCoder.dll'),$true)
    } finally { $archive.Dispose() }
    $webPkg = Join-Path $PSScriptRoot 'lib\aspnet.9.0.23.nupkg'
    if (-not (Test-Path -LiteralPath $webPkg)) {
        Invoke-WebRequest -Uri 'https://api.nuget.org/v3-flatcontainer/microsoft.aspnetcore.app.runtime.win-x64/9.0.23/microsoft.aspnetcore.app.runtime.win-x64.9.0.23.nupkg' -OutFile $webPkg -UseBasicParsing
    }
    if ((Get-FileHash -LiteralPath $webPkg -Algorithm SHA256).Hash -ne '1525B86C1459FA82F510761C78929D8D2FB303474FAAE702374FA5F6E8B215FF') { throw 'Unexpected ASP.NET runtime package' }
    New-Item -ItemType Directory -Path 'lib\aspnet' -Force | Out-Null
    $webArchive = [IO.Compression.ZipFile]::OpenRead($webPkg)
    try {
        foreach ($entry in $webArchive.Entries) {
            if ($entry.FullName -like 'runtimes/win-x64/lib/net9.0/*.dll') {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,(Join-Path $PSScriptRoot ('lib\aspnet\' + $entry.Name)),$true)
            }
            if ($entry.FullName -eq 'THIRD-PARTY-NOTICES.TXT') {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,(Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.TXT'),$true)
            }
        }
    } finally { $webArchive.Dispose() }
    dotnet publish .\PhotoRelay.csproj -c Release --output .\bin\release-app --source https://api.nuget.org/v3/index.json -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
} finally { Pop-Location }
