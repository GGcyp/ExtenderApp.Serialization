# 两个运行时先各自写入独立目录，再交换读取。每次均使用全新目录。
param([switch]$NoRestore)
$ErrorActionPreference = 'Stop'
$options = @()
if ($NoRestore) { $options += '--no-restore' }
$project = Split-Path -Parent $PSScriptRoot
$exchange = Join-Path $project ("TestResults/Exchange-" + [Guid]::NewGuid().ToString('N'))
foreach ($mode in 'export','import') {
    dotnet test $project -c Release @options --filter FullyQualifiedName~Stability.CrossRuntimeTests `
        --environment "EAS_EXCHANGE_DIR=$exchange" --environment "EAS_EXCHANGE_MODE=$mode" `
        --logger "console;verbosity=detailed"
    if ($LASTEXITCODE -ne 0) { throw "跨运行时测试失败，阶段 $mode，样本目录 $exchange" }
}
Write-Output $exchange
