# Install the `pl` operator CLI on Windows, with `olve`, the shared sign-in of the Olve CLIs.
#
#   irm https://<instance>/install.ps1 | iex                                                     # the instance's pl
#   irm https://raw.githubusercontent.com/OliverVea/Olve.Pipelines/main/install.ps1 | iex           # the latest release
#
# Served by an instance, it installs the pl and olve that instance was deployed with
# (/download/pl-win-x64.exe, /download/olve-win-x64.exe); from the repo, the latest GitHub release. $env:PL_API_URL picks an instance, $env:PL_INSTALL_DIR the
# target dir.
$ErrorActionPreference = 'Stop'

$instance = '__OLVE_INSTANCE__'
$releases = 'https://github.com/OliverVea/Olve.Pipelines/releases/latest/download'
$dest = if ($env:PL_INSTALL_DIR) { $env:PL_INSTALL_DIR } else { Join-Path $env:LOCALAPPDATA 'Programs\pl' }

if ($env:PL_API_URL) { $base = $env:PL_API_URL.TrimEnd('/'); $from = "$base/download" }
elseif ($instance.StartsWith('__OLVE')) { $base = ''; $from = $releases }
else { $base = $instance.TrimEnd('/'); $from = "$base/download" }

New-Item -ItemType Directory -Force -Path $dest | Out-Null

foreach ($cli in 'pl', 'olve') {
    $url = "$from/$cli-win-x64.exe"
    $target = Join-Path $dest "$cli.exe"
    Write-Host "Downloading $url ..."
    try { Invoke-WebRequest -Uri $url -OutFile $target }
    catch {
        # An instance or release from before olve was published has none: pl still works on its own login.
        if ($cli -eq 'olve') { Write-Host "Note: $from has no olve yet; pl still signs in to bundled-Dex instances itself."; continue }
        throw
    }
    Write-Host "Installed $cli to $target"
}

$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
if (($userPath -split ';') -notcontains $dest) {
    [Environment]::SetEnvironmentVariable('Path', "$userPath;$dest", 'User')
    Write-Host "Added $dest to your user PATH — restart your shell to pick it up."
}

$login = if ($base) { $base } else { 'https://<instance>' }
Write-Host "Next: pl login --api-url $login"
