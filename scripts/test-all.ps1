<#
.SYNOPSIS
  Shared test runner for GitHub Actions and GitLab CI (issue #50).

.DESCRIPTION
  Runs `dotnet test WinQemu.sln --configuration Release --verbosity normal`
  by default, so a new test project added to the solution runs in CI
  without editing either pipeline.

  Both CIs call this script for the non-integration suites (optionally via
  -Filter to exclude the real-QEMU integration tests) and then run the
  real-QEMU integration suite explicitly, because the GitHub job must
  install QEMU and gate on the TRX result counts (issue #46). That is the
  only intentional per-project test invocation in either pipeline.

.PARAMETER Project
  Project or solution to test. Defaults to WinQemu.sln.

.PARAMETER Filter
  Optional vstest filter, forwarded as --filter.

.PARAMETER Logger
  Optional logger(s), forwarded as --logger (one arg per logger).

.PARAMETER ExtraArgs
  Optional extra arguments forwarded verbatim to `dotnet test`,
  e.g. -ExtraArgs "--no-build" or -ExtraArgs "-p:TreatWarningsAsErrors=true".
#>
param(
    [string]$Project = "WinQemu.sln",
    [string]$Filter,
    [string[]]$Logger,
    [string[]]$ExtraArgs
)

$ErrorActionPreference = "Stop"

$testArgs = @("test", $Project, "--configuration", "Release", "--verbosity", "normal")
if (-not [string]::IsNullOrWhiteSpace($Filter)) {
    $testArgs += @("--filter", $Filter)
}
if ($Logger) {
    foreach ($entry in $Logger) {
        $testArgs += @("--logger", $entry)
    }
}
if ($ExtraArgs) {
    $testArgs += $ExtraArgs
}

Write-Host "Running: dotnet $($testArgs -join ' ')"
& dotnet @testArgs
$exitCode = $LASTEXITCODE
if ($exitCode -ne 0) {
    exit $exitCode
}
