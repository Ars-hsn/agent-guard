# 用命令行运行防御实验室的 18 个场景。
# -EnableIsolation：启用 AppContainer 隔离（会在当前用户下注册容器配置文件，可用 cleanup.ps1 移除）。
#                   不加这个开关时，依赖操作系统边界的场景会如实标为“未执行”。
# -DataDir：数据目录，默认是仓库根目录下的 data-lab（不会碰桌面程序的数据）。
param([switch]$EnableIsolation, [string]$DataDir = '', [string]$Id = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $DataDir) { $DataDir = Join-Path $root 'data-lab' }
$cliProj = Join-Path $root 'src\AgentGuard.Cli\AgentGuard.Cli.csproj'
dotnet build $cliProj -nologo -v q | Out-Null
$cli = Join-Path $root 'src\AgentGuard.Cli\bin\Debug\net10.0-windows\agentguard-cli.dll'
$a = @('lab', 'run', '--home', $DataDir)
if ($EnableIsolation) { $a += '--enable-isolation' }
if ($Id) { $a += @('--id', $Id) }
dotnet $cli @a
exit $LASTEXITCODE
