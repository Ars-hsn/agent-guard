# 运行自动化测试。-Category 可取 PolicyUnit / AuthorizationSim / ControlledRun / OsBoundary / Integrations，不填则全部运行。
param([string]$Category = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $root 'tests\AgentGuard.Tests\AgentGuard.Tests.csproj'
if ($Category -eq 'Integrations') { dotnet test $proj -nologo --filter 'FullyQualifiedName~AgentGuard.Tests.Integrations' }
elseif ($Category) { dotnet test $proj -nologo --filter "Category=$Category" }
else { dotnet test $proj -nologo }
exit $LASTEXITCODE
