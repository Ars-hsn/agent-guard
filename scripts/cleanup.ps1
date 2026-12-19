# 恢复到使用 Agent Guard 之前的状态。
# 1) 移除 Agent Guard 注册过的 AppContainer 容器配置文件和它加过的目录访问项；
# 2) 加 -DeleteData 时删除数据目录（审计日志、工作区、实验室记录都会一起删除）。
# 3) 加 -Orphans 时，把当前用户下其他数据目录留下的 Agent Guard 容器配置文件也删掉
#    （例如数据目录被直接删除后留下的）。使用前请先关闭所有 Agent Guard 窗口。
# 不需要管理员权限。不会碰 Codex / Claude Code 的任何配置（Agent Guard 从未改过它们）。
param([string]$DataDir = '', [switch]$DeleteData, [switch]$Orphans)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$cli = Get-ChildItem $root -Recurse -Filter agentguard-cli.exe -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $cli) { Write-Host '没有找到 agentguard-cli.exe，请先编译或在发布目录里运行。'; exit 1 }
if (-not $DataDir) { $DataDir = Join-Path $cli.DirectoryName 'data' }
if (Test-Path $DataDir) {
    if ($Orphans) { & $cli.FullName isolation remove --orphans --home $DataDir } else { & $cli.FullName isolation remove --home $DataDir }
    if ($DeleteData) { Remove-Item $DataDir -Recurse -Force; Write-Host "已删除数据目录：$DataDir" }
} elseif ($Orphans) {
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ("agentguard-cleanup-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    & $cli.FullName isolation remove --orphans --home $tmp
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
} else { Write-Host "数据目录不存在：$DataDir（没有需要清理的内容）" }
