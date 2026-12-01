$ErrorActionPreference = 'Stop'

#Run in a separate job to avoid keeping the legacy nuget versioning assembly in memory.
Start-Job {
  #Use the v1 bootstrap, which supports the binary module package format
  $moduleFastUri = 'https://github.com/JustinGrote/ModuleFast/releases/download/v1.0.0/ModuleFast.ps1'
  iwr $moduleFastUri | iex
  Install-ModuleFast -NoPSModulePathUpdate
} | Receive-Job -Wait -AutoRemoveJob

# HACK: There's a problem in CI with the modulepath on windows, will fix this later
if ($isWindows) {
  $mfPath = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'powershell/Modules'
  $env:PSModulePath = "$mfPath;$env:PSModulePath"
}

Push-Location $PSScriptRoot
try {
  Invoke-Build @args
} finally {
  Pop-Location
}
