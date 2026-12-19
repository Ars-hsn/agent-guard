# 构建 Windows 交付版本：发布桌面程序和命令行到 releases\AgentGuard-<版本>\，并打成 ZIP。
# 默认自带 .NET 运行时（self-contained），解压即可运行，不用另装 .NET。
# 加 -FrameworkDependent 生成小体积版本，目标电脑需要已装 .NET 10 桌面运行时。
param([switch]$FrameworkDependent)
$SelfContained = -not $FrameworkDependent
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
# 用 Windows 自带的 bsdtar：PATH 里可能先找到 Git 的 GNU tar，它会把 C: 当成远程主机。
$tar = Join-Path $env:SystemRoot 'System32\tar.exe'
$version = '0.2.0'
$name = "AgentGuard-$version-win-x64" + $(if ($SelfContained) { '' } else { '-framework-dependent' })
$out = Join-Path $root "releases\$name"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
$sc = if ($SelfContained) { 'true' } else { 'false' }
dotnet publish (Join-Path $root 'src\AgentGuard.App\AgentGuard.App.csproj') -c Release -r win-x64 --self-contained $sc -o $out -nologo -v q -p:DebugType=none -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
dotnet publish (Join-Path $root 'src\AgentGuard.Cli\AgentGuard.Cli.csproj') -c Release -r win-x64 --self-contained $sc -o $out -nologo -v q -p:DebugType=none -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Get-ChildItem $out -Filter *.pdb | Remove-Item -Force
# 文档：根目录的全部说明文件和 docs\ 目录。
Get-ChildItem $root -Filter *.md -File | Copy-Item -Destination $out
Copy-Item (Join-Path $root 'LICENSE') $out
Copy-Item (Join-Path $root 'docs') (Join-Path $out 'docs') -Recurse
New-Item -ItemType Directory -Force (Join-Path $out 'scripts') | Out-Null
Copy-Item (Join-Path $root 'scripts\cleanup.ps1') (Join-Path $out 'scripts')
Copy-Item (Join-Path $root 'examples') (Join-Path $out 'examples') -Recurse
Copy-Item (Join-Path $root 'profiles') (Join-Path $out 'profiles') -Recurse
# 交付包里不带任何数据目录。
foreach ($d in 'data', 'data-lab') { $p = Join-Path $out $d; if (Test-Path $p) { Remove-Item $p -Recurse -Force } }
# 用系统自带的 tar 生成 ZIP（条目使用正斜杠，其他系统也能正常解压）。
$zip = Join-Path $root "releases\$name.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
& $tar -a -c -f $zip -C (Join-Path $root 'releases') $name
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
# 源码包：不含编译产物、发布目录和任何数据目录。
$srcZip = Join-Path $root "releases\AgentGuard-$version-src.zip"
if (Test-Path $srcZip) { Remove-Item $srcZip -Force }
& $tar -a -c -f $srcZip -C $root --exclude bin --exclude obj --exclude releases --exclude data --exclude data-lab --exclude TestResults --exclude .vs `
    AgentGuard.sln Directory.Build.props policy-engine runner integrations security-lab src tests profiles examples docs scripts `
    LICENSE README.en.md CONTRIBUTING.md .gitignore .gitattributes .github README.md ARCHITECTURE.md THREAT_MODEL.md SECURITY.md POLICY_REFERENCE.md PROTECTION_COVERAGE.md CODEX_INTEGRATION.md CLAUDE_INTEGRATION.md TEST_REPORT.md USER_GUIDE_ZH.md CHANGELOG.md
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$lines = foreach ($f in $zip, $srcZip) { "{0}  {1}" -f (Get-FileHash $f -Algorithm SHA256).Hash.ToLower(), (Split-Path $f -Leaf) }
$lines | Set-Content (Join-Path $root "releases\SHA256SUMS.txt") -Encoding ascii
Write-Host "发布目录：$out"
Write-Host "程序包：$zip"
Write-Host "源码包：$srcZip"
$lines | ForEach-Object { Write-Host "SHA-256  $_" }
