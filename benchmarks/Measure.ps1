# 先构建，再按运行时顺序执行，避免两套基准争用处理器。
param([switch]$RuntimeOnly, [string]$FocusMask, [switch]$NoRestore)
$ErrorActionPreference = "Stop"
Push-Location $PSScriptRoot
try {
    if ($NoRestore) { dotnet build -c Release --no-restore }
    else { dotnet build -c Release }
    if ($LASTEXITCODE -ne 0) { throw "构建失败" }
    foreach ($tf in 'net8.0','net10.0') {
        $dll = "bin/Release/$tf/ExtenderApp.Serialization.Benchmarks.dll"
        if (!$RuntimeOnly) {
            $log = "bin/$tf.log"
            dotnet $dll --matrix *> $log
            if ($LASTEXITCODE -ne 0) { throw "基准失败，详见 $log" }
            Get-Content $log | Where-Object { $_.StartsWith('RESULT ') } |
                ForEach-Object { $_.Substring(7) } | Set-Content "$tf.csv" -Encoding utf8
        }
        if ($FocusMask) {
            $log = "bin/$tf-focus.log"
            dotnet $dll --focus $FocusMask *> $log
            if ($LASTEXITCODE -ne 0) { throw "复测失败，详见 $log" }
            Get-Content $log | Where-Object { $_.StartsWith('RESULT ') } |
                ForEach-Object { $_.Substring(7) } | Set-Content "$tf-focus.csv" -Encoding utf8
        }
        "Sample,Operation,Milliseconds,AllocatedB" | Set-Content "$tf-first.csv" -Encoding utf8
        foreach ($trial in 1..9) {
            foreach ($sample in 'Player','Ints1024','Map1024') {
                foreach ($phase in 'Resolve','Write') {
                    dotnet $dll --first $sample $phase | Add-Content "$tf-first.csv" -Encoding utf8
                    if ($LASTEXITCODE -ne 0) { throw "$tf 首次调用失败" }
                }
            }
        }
        dotnet $dll --parallel | Set-Content "$tf-parallel.csv" -Encoding utf8
        if ($LASTEXITCODE -ne 0) { throw "$tf 并发测量失败" }
    }
}
finally {
    Pop-Location
}
