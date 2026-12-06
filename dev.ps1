param(
    [ValidateSet('desktop', 'webdav', 'windows')]
    [string]$Task = 'desktop'
)

$ErrorActionPreference = 'Stop'
$configuration = @{}
foreach ($line in Get-Content -LiteralPath (Join-Path $PSScriptRoot '.env') -Encoding utf8) {
    if ([string]::IsNullOrWhiteSpace($line) -or $line.TrimStart().StartsWith('#')) { continue }
    $name, $value = $line.Split('=', 2)
    $configuration[$name.Trim()] = $value.Trim().Trim('"').Trim("'")
}

Push-Location (Join-Path $PSScriptRoot 'windows')
try {
    switch ($Task) {
        'desktop' {
            $filename = [IO.Path]::GetFullPath($configuration.AXES_DEV_SETTINGS_FILE, $PSScriptRoot)
            $settings = @{
                PollIntervalSeconds = [int]$configuration.AXES_DEV_POLL_INTERVAL_SECONDS
                Connections = @(@{
                    Id = [guid]$configuration.AXES_DEV_CONNECTION_ID
                    Name = $configuration.AXES_DEV_CONNECTION_NAME
                    Url = $configuration.AXES_DEV_FOLDER_URL
                    LocalFolder = [IO.Path]::GetFullPath($configuration.AXES_DEV_LOCAL_FOLDER, $PSScriptRoot)
                    UseCloudFiles = $true
                    Enabled = $true
                    ExcludedPaths = @()
                })
            }
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($filename)) | Out-Null
            [IO.File]::WriteAllText($filename, ($settings | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
            dotnet run --project src/Axes.Desktop -c Release -- --settings $filename
        }
        'webdav' {
            dotnet run --project tools/Axes.WebDavChecks -c Release -- $configuration.AXES_DEV_SERVER_URL
        }
        'windows' {
            dotnet run --project tools/Axes.WindowsChecks -c Release -- $configuration.AXES_DEV_FOLDER_URL
        }
    }
    if ($LASTEXITCODE -ne 0) { throw "The $Task command failed with exit code $LASTEXITCODE." }
}
finally { Pop-Location }
