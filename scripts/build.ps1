# 编译整个解决方案（Debug）。不需要管理员权限。
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
dotnet build (Join-Path $root 'AgentGuard.sln') -nologo -v minimal
exit $LASTEXITCODE
