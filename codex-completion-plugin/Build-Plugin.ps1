[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $OutputDirectory,
    [string] $DesktopExecutable
)

$ErrorActionPreference = 'Stop'
$workspace = Split-Path -Parent $PSScriptRoot
$desktopProject = Join-Path $workspace 'codex-completion-panel'
$publish = Join-Path $desktopProject '.verify/publish-embedded'
$output = [IO.Path]::GetFullPath($OutputDirectory)
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($output))
if (-not $drive.IsReady -or $drive.AvailableFreeSpace -lt 16MB) {
    throw 'The plugin output volume is unavailable or short on space.'
}

$env:DOTNET_CLI_HOME = Join-Path $desktopProject '.verify/dotnet'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
dotnet publish (Join-Path $desktopProject 'CompletionPanel.csproj') -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:EnableSingleFileAnalyzer=false -p:NuGetAudit=false -p:DebugType=none --nologo -o $publish
if ($LASTEXITCODE -ne 0) {
    throw "Windows host build exited with code $LASTEXITCODE."
}

$plugin = Join-Path $output 'plugins/codex-completion-panel'
$marketplace = Join-Path $output '.agents/plugins'
$ui = Join-Path $plugin 'ui'
$binary = Join-Path $plugin 'bin'
foreach ($directory in @($marketplace, $ui, $binary)) {
    [void][IO.Directory]::CreateDirectory($directory)
}

foreach ($file in @('plugin.json', 'mcp.json', 'server.mjs', 'desktop.mjs', 'local-panel.mjs')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination (Join-Path $plugin $file)
}
foreach ($file in @('panel.html', 'panel.css', 'panel.js')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "ui/$file") -Destination (Join-Path $ui $file)
}
Copy-Item -LiteralPath (Join-Path $desktopProject 'Assets/Vinyl-Amber.jpg') -Destination (Join-Path $ui 'Vinyl-Amber.jpg')
Copy-Item -LiteralPath (Join-Path $publish 'CodexCompletionPanel.exe') -Destination (Join-Path $binary 'CodexCompletionPanel.exe')

$launch = if ($DesktopExecutable) { @{ executable = [IO.Path]::GetFullPath($DesktopExecutable) } } else { @{} }
$utf8 = [Text.UTF8Encoding]::new($false)
[IO.File]::WriteAllText((Join-Path $plugin 'launch.json'), (ConvertTo-Json $launch), $utf8)
$marketplaceManifest = @{
    name = 'completion-panel-local'
    interface = @{ displayName = '本机完工提醒' }
    plugins = @(@{
        name = 'codex-completion-panel'
        source = @{ source = 'local'; path = './plugins/codex-completion-panel' }
        policy = @{ installation = 'AVAILABLE'; authentication = 'ON_INSTALL' }
        category = 'Productivity'
    })
}
[IO.File]::WriteAllText((Join-Path $marketplace 'marketplace.json'),
    (ConvertTo-Json $marketplaceManifest -Depth 8), $utf8)
Write-Output $output
