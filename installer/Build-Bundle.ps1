# Builds LanDrive-netN-win-x64-setup.exe: a WiX bundle that installs WinFsp (if it is missing) and then the LanDrive MSI.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$MsiPath,
    [Parameter(Mandatory)][string]$WinFspMsiPath,
    [Parameter(Mandatory)][ValidateSet('8', '10')][string]$DotNetMajor,
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$ProductVersion = '0.1.0',
    [string]$WixPath = 'wix',
    [string]$OutputPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$msi = (Resolve-Path -LiteralPath $MsiPath).Path
$winfsp = (Resolve-Path -LiteralPath $WinFspMsiPath).Path
if (-not $OutputPath) { $OutputPath = "artifacts/LanDrive-net$DotNetMajor-win-x64-setup.exe" }
$output = [IO.Path]::GetFullPath($OutputPath)
$outputDirectory = Split-Path -Parent $output
New-Item -ItemType Directory -Force -Path $outputDirectory | Out-Null
$wxsPath = Join-Path $outputDirectory "LanDrive-net$DotNetMajor-bundle.wxs"
# One UpgradeCode per variant: a newer setup replaces the older one. Never change them after the first release.
$upgradeCodes = @{
    '8' = '{C0DD6264-CD09-4DF5-87D0-DE9ECD6DB88B}'
    '10' = '{79D57089-B788-4326-B073-F23E76A9C6BA}'
}
$icon = (Resolve-Path (Join-Path $PSScriptRoot '../src/LanDrive.App/Assets/app.ico')).Path
$logo = (Resolve-Path (Join-Path $PSScriptRoot '../src/LanDrive.App/Assets/app.png')).Path
$license = 'https://github.com/alexsys87/LanDrive/blob/main/LICENSE'

# WinFsp is detected by its registry key (the .NET binding of LanDrive finds the driver the same way). It stays
# installed when LanDrive is removed: other programs (rclone, SSHFS-Win) may use it.
$wxs = @"
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs"
     xmlns:bal="http://wixtoolset.org/schemas/v4/wxs/bal"
     xmlns:util="http://wixtoolset.org/schemas/v4/wxs/util">
  <Bundle Name="LanDrive (.NET $DotNetMajor)" Version="$ProductVersion" Manufacturer="alexsys87"
          UpgradeCode="$($upgradeCodes[$DotNetMajor])" IconSourceFile="$icon"
          AboutUrl="https://github.com/alexsys87/LanDrive" HelpUrl="https://github.com/alexsys87/LanDrive/issues">
    <BootstrapperApplication>
      <bal:WixStandardBootstrapperApplication LicenseUrl="$license" Theme="hyperlinkLicense" LogoFile="$logo" ShowVersion="yes" />
    </BootstrapperApplication>
    <util:RegistrySearch Id="WinFspSearch" Root="HKLM" Key="SOFTWARE\WinFsp" Value="InstallDir" Variable="WinFspInstallDir" Bitness="always32" />
    <Chain>
      <MsiPackage Id="WinFsp" SourceFile="$winfsp" Permanent="yes" Vital="yes" Visible="yes"
                  InstallCondition="NOT WinFspInstallDir" />
      <MsiPackage Id="LanDrive" SourceFile="$msi" Vital="yes" />
    </Chain>
  </Bundle>
</Wix>
"@
Set-Content -LiteralPath $wxsPath -Value $wxs -Encoding utf8

# Bundle extensions in the local extension cache (.wix in the current folder), next to any global ones.
foreach ($extension in 'WixToolset.Bal.wixext/5.0.2', 'WixToolset.Util.wixext/5.0.2') {
    & $WixPath extension add $extension
    if ($LASTEXITCODE -ne 0) { throw "wix extension add $extension failed with exit code $LASTEXITCODE" }
}
& $WixPath extension list

& $WixPath build -arch x64 -ext WixToolset.Bal.wixext -ext WixToolset.Util.wixext -o $output $wxsPath
if ($LASTEXITCODE -ne 0) { throw "wix build failed with exit code $LASTEXITCODE" }
Get-Item -LiteralPath $output | Select-Object Name, Length
