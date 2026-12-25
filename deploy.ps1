# LEGACY SCRIPT - do not use for the DH5 plugin.
#
# This script deployed the old DH4 WinForms build from ..\RotationHelper\bin\Release\net8.0-windows
# to %APPDATA%\Dungeon Helper. The current DH5 plugin is built from RotationHelper.DH5 and
# deployed with the signed bundle script below.
#
# Usage: pwsh .\deploy.ps1  (forwards all arguments to sign-and-deploy.ps1)

param(
    [Parameter(ValueFromRemainingArguments = $true)]
    [object[]]$ForwardArgs
)

$dh5Script = Join-Path $PSScriptRoot "RotationHelper.DH5\signing\sign-and-deploy.ps1"
if (-not (Test-Path -LiteralPath $dh5Script)) {
    Write-Error "DH5 deploy script not found: $dh5Script"
    exit 1
}

& $dh5Script @ForwardArgs
