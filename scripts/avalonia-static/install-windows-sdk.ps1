# Installs the Windows SDK that SkiaSharp 4.159.0 and ANGLE's Chromium toolchain
# (build/toolchain/win/setup_toolchain.py SDK_VERSION) pin. GitHub's Windows images
# stop at 10.0.26100.0. The installer is the one listed in the winget manifest
# for Microsoft.WindowsSDK.10.0.28000 10.0.28000.2957.
$ErrorActionPreference = 'Stop'

$version = '10.0.28000.0'
$url = 'https://download.microsoft.com/download/e6cfffdc-0d3e-4c6c-96d7-d491da459a07/KIT_BUNDLE_WINDOWSSDK_MEDIACREATION/winsdksetup.exe'
$sha256 = 'E8E264ACA8BC34ABDF592352BF09F986A85CDB96DB0EFBA405CA9E149181FE61'
$features = @('OptionId.DesktopCPPx86', 'OptionId.DesktopCPPx64', 'OptionId.DesktopCPParm64')
$root = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10'

# Chromium's setup_toolchain.py requires every INCLUDE and LIB directory that
# vcvarsall.bat sets for x86, x64 and ARM64 to exist.
$required = @('ucrt', 'um', 'shared', 'winrt', 'cppwinrt' | ForEach-Object { "Include\$version\$_" })
foreach ($arch in 'x86', 'x64', 'arm64') {
    $required += "Lib\$version\ucrt\$arch\ucrt.lib", "Lib\$version\um\$arch\kernel32.lib"
}
function Get-MissingPaths { @($required | Where-Object { -not (Test-Path (Join-Path $root $_)) }) }

if ((Get-MissingPaths).Count -eq 0) {
    Write-Host "Windows SDK $version is already installed"
} else {
    $temp = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }
    $installer = Join-Path $temp 'winsdksetup.exe'
    $log = Join-Path $temp 'winsdksetup.log'
    Invoke-WebRequest -Uri $url -OutFile $installer
    $actual = (Get-FileHash -Path $installer -Algorithm SHA256).Hash
    if ($actual -ne $sha256) {
        throw "winsdksetup.exe SHA-256 mismatch: expected $sha256, got $actual"
    }
    $arguments = @('/features') + $features + @('/quiet', '/norestart', '/ceip', 'off', '/log', "`"$log`"")
    $process = Start-Process -FilePath $installer -ArgumentList $arguments -Wait -PassThru
    if ($process.ExitCode -notin 0, 3010) {
        if (Test-Path $log) { Get-Content $log -Tail 50 }
        throw "Windows SDK $version installation failed with exit code $($process.ExitCode)"
    }
    $missing = Get-MissingPaths
    if ($missing.Count -ne 0) {
        throw "Windows SDK $version is incomplete; missing: $($missing -join ', ')"
    }
    Write-Host "Installed Windows SDK $version"
}

if ($env:GITHUB_OUTPUT) {
    "version=$version" | Add-Content -Path $env:GITHUB_OUTPUT
}
